// The count rules, with no storage or HTTP: testable alone (CountRulesTests).
using System.Text.RegularExpressions;

namespace HsMobileOps.TokenFunction.Counting;

public sealed record BinInput(string BinId, string Location = "", string Description = "", string AssignedTo = "");

public sealed record AddResult(IReadOnlyList<BinInput> Added, int Duplicates, IReadOnlyList<string> Errors);

public static partial class CountRules
{
    /// <summary>
    /// Why a new count's bins don't cover its locations, else null (user, 7 Dec 2026): every bin is in one of
    /// the store's locations, and every location of the count - the one it is of, or the store's every one -
    /// has at least one bin. Null when the store's locations are not known.
    /// </summary>
    public static string? LocationProblem(IReadOnlyList<BinInput> bins, IReadOnlyList<string> storeLocations, string countLocation)
    {
        if (storeLocations.Count == 0) return null;
        var known = storeLocations.Select(l => l.Trim()).Where(l => l.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var given = bins.Where(b => !string.IsNullOrWhiteSpace(b.BinId)).ToList();
        var noPlace = given.Where(b => string.IsNullOrWhiteSpace(b.Location)).Select(b => b.BinId.Trim()).ToList();
        if (noPlace.Count > 0) return $"Every bin needs a location. No location: {List(noPlace)}.";
        var unknown = given.Where(b => !known.Contains(b.Location.Trim())).Select(b => b.Location.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (unknown.Count > 0) return $"Not a location of this store: {List(unknown)}.";
        var outside = countLocation.Length > 0 ? given.Where(b => !b.Location.Trim().Equals(countLocation, StringComparison.OrdinalIgnoreCase)).Select(b => b.BinId.Trim()).ToList() : [];
        if (outside.Count > 0) return $"This count is of {countLocation} only, so its bins must be in {countLocation}. Not in it: {List(outside)}.";
        var needed = countLocation.Length > 0 ? [countLocation] : known.Order(StringComparer.OrdinalIgnoreCase).ToList();
        var covered = given.Select(b => b.Location.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = needed.Where(l => !covered.Contains(l)).ToList();
        return missing.Count > 0 ? $"Every location needs at least one bin. No bins yet: {List(missing)}." : null;
    }

    /// <summary>
    /// A count without bins: one bin per location of the count, or one for the whole store when it has no locations.
    /// The bin's ID is never a location's own name: apps from before this would take a scanned location label for the bin.
    /// </summary>
    public static IReadOnlyList<BinInput> LocationUnits(IReadOnlyList<string> storeLocations, string countLocation, string storeId)
    {
        var locs = (countLocation.Length > 0 ? [countLocation] : storeLocations).Select(l => l.Trim()).Where(l => l.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var taken = new HashSet<string>(storeLocations.Concat(locs).Select(l => l.Trim()), StringComparer.OrdinalIgnoreCase);
        string IdFor(string name)
        {
            var stem = Regex.Replace(NormalizeBin(name), "[^A-Z0-9._-]", "-");
            for (var n = 1; ; n++)
            {
                var end = n == 1 ? "-ALL" : $"-ALL{n}";
                var id = stem[..Math.Min(stem.Length, 20 - end.Length)] + end;
                if (taken.Add(id)) return id;
            }
        }
        return locs.Count == 0 ? [new BinInput(IdFor(storeId))] : locs.Select(l => new BinInput(IdFor(l), l)).ToList();
    }

    /// <summary>A message or log line of a count without bins, naming its locations instead of its bins. Other counts: as it is.</summary>
    public static string Words(CountHeader h, IEnumerable<CountBin> bins, string text)
    {
        if (!h.NoBins || text.Length == 0) return text;
        foreach (var b in bins.OrderByDescending(b => b.BinId.Length))
            text = Regex.Replace(text, $"(?<![A-Z0-9._-])(?<word>[Bb]in )?{Regex.Escape(b.BinId)}(?![A-Z0-9_-])", m =>
                (m.Groups["word"].Value switch { "" => "", "Bin " => "Location ", _ => "location " }) + PlaceOf(h, b));
        text = Regex.Replace(text, @"\bbin(s?)\b", "location$1");
        return Regex.Replace(text, @"\bBin(s?)\b", "Location$1");
    }

    /// <summary>What a count without bins calls one of its bins: the location, or the store when it has none.</summary>
    public static string PlaceOf(CountHeader h, CountBin b) => b.Location.Length > 0 ? b.Location : h.Store;

    private static string List(IReadOnlyList<string> xs) => string.Join(", ", xs.Take(10)) + (xs.Count > 10 ? $" and {xs.Count - 10} more" : "");
}

/// <summary>An item counted in this count and in another open count of the same store (same stock key).</summary>
public sealed record Overlap(string StockKey, string ItemId, string OtherCountId, bool OtherAccepted,
    decimal ThisQuantity, IReadOnlyList<string> ThisBins, decimal OtherQuantity, IReadOnlyList<string> OtherBins, bool SameBin, string Decision);

public static partial class CountRules
{
    public const int MaxBins = 2000;

    /// <summary>A bin this worker may count: not assigned, assigned to them, or being counted by them now (user, 15 Dec 2026). No user known: every bin.</summary>
    public static bool MayCount(CountBin b, string user) =>
        b.AssignedTo.Length == 0 || user.Length == 0 || b.AssignedTo.Equals(user, StringComparison.OrdinalIgnoreCase)
        || b.ClaimedBy.Equals(user, StringComparison.OrdinalIgnoreCase);

    public static bool ToDo(CountBin b) => b.State is BinStates.NotStarted or BinStates.Counting or BinStates.RecountRequested;
    public const int MaxGenerate = 500;

    [GeneratedRegex("^[A-Z0-9._-]{1,20}$")]
    private static partial Regex BinPattern();

    private static string Shown(string id) => id.Trim() is { Length: > 60 } t ? t[..60] + "..." : id.Trim();

    public static string NormalizeBin(string? id) => (id ?? "").Trim().ToUpperInvariant();

    /// <summary>prefix + start..start+count-1, zero-padded to digits: F, 1, 2, 12 -> F01..F12.</summary>
    public static IReadOnlyList<string> Generate(string prefix, int start, int digits, int count)
    {
        if (count < 1 || count > MaxGenerate) throw new ArgumentException($"Number of bins must be 1 to {MaxGenerate}.");
        if (start < 0 || digits < 1 || digits > 6) throw new ArgumentException("Start must be 0 or more and digits 1 to 6.");
        var p = NormalizeBin(prefix);
        return Enumerable.Range(start, count).Select(i => p + i.ToString().PadLeft(digits, '0')).ToList();
    }

    /// <summary>
    /// Adds bins to a list: invalid names are reported by row (row 2 is the first after the header of
    /// an upload), names already there are skipped and counted, nothing else is refused.
    /// </summary>
    public static AddResult Add(IEnumerable<CountBin> existing, IEnumerable<BinInput> rows, int firstRow = 1)
    {
        var have = new HashSet<string>(existing.Select(b => b.BinId), StringComparer.OrdinalIgnoreCase);
        var added = new List<BinInput>();
        var errors = new List<string>();
        var dup = 0;
        var row = firstRow - 1;
        foreach (var r in rows)
        {
            row++;
            var id = NormalizeBin(r.BinId);
            if (id.Length == 0) continue;
            if (!BinPattern().IsMatch(id)) { errors.Add($"row {row}: \"{Shown(r.BinId)}\" is not a valid bin (letters, digits, - _ . up to 20)"); continue; }
            if (!have.Add(id)) { dup++; continue; }
            if (have.Count > MaxBins) { errors.Add($"row {row}: a count can have at most {MaxBins} bins"); break; }
            added.Add(new BinInput(id, (r.Location ?? "").Trim(), (r.Description ?? "").Trim(), (r.AssignedTo ?? "").Trim().ToUpperInvariant()));
        }
        return new AddResult(added, dup, errors);
    }

    /// <summary>The bins template (CSV): header Bin, Location, Description and two example rows.</summary>
    public const string TemplateCsv = "Bin,Location,Description\r\nF01,A-01,Front shelf 1\r\nF02,A-01,Front shelf 2\r\n";

    /// <summary>Rows of an uploaded CSV made from the template. Throws when the header is not the template's.</summary>
    public static IReadOnlyList<BinInput> ParseCsv(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n').Where(l => l.Trim().Length > 0).ToList();
        if (lines.Count == 0 || !lines[0].Trim().TrimStart('﻿').StartsWith("Bin", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The first row must be the template header: Bin, Location, Description.");
        return lines.Skip(1).Select(l =>
        {
            var c = SplitCsv(l);
            return new BinInput(c.ElementAtOrDefault(0) ?? "", c.ElementAtOrDefault(1) ?? "", c.ElementAtOrDefault(2) ?? "");
        }).ToList();
    }

    private static List<string> SplitCsv(string line)
    {
        var cells = new List<string>();
        var cur = new System.Text.StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (quoted)
            {
                if (ch == '"' && i + 1 < line.Length && line[i + 1] == '"') { cur.Append('"'); i++; }
                else if (ch == '"') quoted = false;
                else cur.Append(ch);
            }
            else if (ch == '"') quoted = true;
            else if (ch == ',' || ch == ';') { cells.Add(cur.ToString()); cur.Clear(); }
            else cur.Append(ch);
        }
        cells.Add(cur.ToString());
        return cells;
    }

    /// <summary>The count's state, from its header and its bins (deleted bins don't count).</summary>
    public static string State(CountHeader h, IEnumerable<CountBin> bins)
    {
        if (h.Cancelled) return CountStates.Cancelled;
        if (h.Posted is not null) return CountStates.Posted;
        if (h.JournalId.Length > 0) return CountStates.JournalCreated;
        if (h.JournalRequested) return CountStates.JournalWaiting;
        if (!h.Released) return CountStates.Draft;
        var live = bins.Where(b => !b.IsDeleted).ToList();
        if (live.Count == 0 || live.Any(b => b.State is BinStates.NotStarted or BinStates.Counting)) return CountStates.Counting;
        if (live.All(b => b.State == BinStates.Accepted)) return CountStates.Accepted;
        if (live.Any(b => b.State == BinStates.RecountRequested)) return CountStates.Recounts;
        return CountStates.Review;
    }

    /// <summary>Open: still being worked on, so its items can clash with another count's journal.</summary>
    public static bool IsOpen(string state) =>
        state is CountStates.Counting or CountStates.Recounts or CountStates.Review or CountStates.Accepted or CountStates.JournalWaiting;

    /// <summary>
    /// Totals per stock key from the accepted version of every live bin - what the journal will hold,
    /// before overlap decisions.
    /// </summary>
    public static Dictionary<string, (CountLine Key, decimal Quantity, List<string> Bins)> Totals(
        IEnumerable<CountBin> bins, Func<CountBin, BinVersion, IReadOnlyList<CountLine>> linesOf)
    {
        var t = new Dictionary<string, (CountLine Key, decimal Quantity, List<string> Bins)>();
        foreach (var b in bins.Where(b => !b.IsDeleted))
        {
            var v = b.Accepted ?? (b.State == BinStates.Accepted ? b.Latest : null);
            if (v is null || v.Empty) continue;
            foreach (var l in linesOf(b, v))
            {
                if (t.TryGetValue(l.StockKey, out var cur)) { cur.Bins.Add(b.BinId); t[l.StockKey] = (cur.Key, cur.Quantity + l.Quantity, cur.Bins); }
                else t[l.StockKey] = (l, l.Quantity, [b.BinId]);
            }
        }
        return t;
    }

    /// <summary>
    /// Items this count shares with other open counts of the same store. A journal sets the whole
    /// stock key (bins are not D365FO dimensions), so each one needs a decision before the journal.
    /// The other count's totals use its accepted versions, or its latest ones while it is still open.
    /// </summary>
    public static List<Overlap> Overlaps(CountHeader me, Dictionary<string, (CountLine Key, decimal Quantity, List<string> Bins)> mine,
        IEnumerable<(CountView Other, Func<CountBin, BinVersion, IReadOnlyList<CountLine>> LinesOf)> others)
    {
        var list = new List<Overlap>();
        foreach (var (other, linesOf) in others)
        {
            if (other.Header.CountId == me.CountId || other.Header.Store != me.Store || !IsOpen(other.State)) continue;
            var theirs = new Dictionary<string, (decimal Quantity, List<string> Bins)>();
            foreach (var b in other.Bins.Where(b => !b.IsDeleted))
            {
                var v = b.Accepted ?? b.Latest;
                if (v is null || v.Empty) continue;
                foreach (var l in linesOf(b, v))
                {
                    var cur = theirs.GetValueOrDefault(l.StockKey, (0m, new List<string>()));
                    cur.Item2.Add(b.BinId);
                    theirs[l.StockKey] = (cur.Item1 + l.Quantity, cur.Item2);
                }
            }
            foreach (var (key, t) in theirs)
            {
                if (!mine.TryGetValue(key, out var m)) continue;
                var decision = me.Overlaps.FirstOrDefault(d => d.StockKey == key && d.OtherCountId == other.Header.CountId)?.Decision ?? "";
                list.Add(new Overlap(key, m.Key.ItemId, other.Header.CountId, other.State == CountStates.Accepted,
                    m.Quantity, m.Bins.Distinct().ToList(), t.Quantity, t.Bins.Distinct().ToList(),
                    m.Bins.Intersect(t.Bins, StringComparer.OrdinalIgnoreCase).Any(), decision));
            }
        }
        return list;
    }

    /// <summary>The journal quantity of one stock key after its overlap decisions.</summary>
    public static decimal Decide(decimal mine, IEnumerable<Overlap> overlaps)
    {
        var q = mine;
        foreach (var o in overlaps)
        {
            if (o.Decision == "Sum") q += o.OtherQuantity;
            else if (o.Decision == "Other") q = o.OtherQuantity;
        }
        return q;
    }
}
