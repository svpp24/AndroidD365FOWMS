// The portal's Data inquiry page (admins, user 1 Dec 2026): the middleware's own copy of the items
// (hsmo-sku) to look at and filter - items, barcodes, variants, units, categories - for the whole
// company or as one store's handhelds get it. Read-only; a query reads the copy's files, a page at a time.
using System.Text.Json;
using HsMobileOps.TokenFunction.Counting;

namespace HsMobileOps.TokenFunction.Sku;

public sealed record InquiryAnswer(string Area, IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<string>> Rows, int Total, int Page, int PageSize,
    string BuiltAtUtc, string Store, bool StoreByAssortment);

public static class InquiryAreas
{
    public const int PageSize = 100;

    /// <summary>Each area's columns, as the copy's rows hold them (docs: HSMobileOpsSkuPageService).</summary>
    public static readonly IReadOnlyDictionary<string, string[]> Columns = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["ITEMS"] = ["Item", "Name", "Inventory unit", "Purchase unit", "Sales unit", "Batch", "Serial", "Location", "Active", "Category"],
        ["BARCODES"] = ["Barcode", "Item", "Quantity", "Unit", "Configuration", "Size", "Colour", "Style", "Blocked"],
        ["VARIANTS"] = ["Item", "Configuration", "Size", "Colour", "Style"],
        ["UNITS"] = ["Item", "Inventory unit", "Purchase unit", "Sales unit", "Units it can be counted in (1 unit = n inventory units)"],
        ["CATEGORIES"] = ["Category", "Level", "Items"],
    };

    private static readonly HashSet<int> Flags = [5, 6, 7, 8];

    /// <summary>A copy row as text cells: yes/no for the item flags, the units list as "BOX = 12; EA = 1".</summary>
    public static string[] Cells(string area, JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Array) return [];
        var n = row.GetArrayLength();
        var cells = new string[n];
        for (var i = 0; i < n; i++)
        {
            var e = row[i];
            if (area == "UNITS" && i == 4 && e.ValueKind == JsonValueKind.Array)
                cells[i] = string.Join("; ", e.EnumerateArray().Where(u => u.ValueKind == JsonValueKind.Array && u.GetArrayLength() >= 2)
                    .Select(u => $"{Text(u[0])} = {Text(u[1])}"));
            else
                cells[i] = Text(e);
            if (area == "ITEMS" && Flags.Contains(i) || area == "BARCODES" && i == 8) cells[i] = cells[i] is "1" or "true" ? "Yes" : "No";
        }
        return cells;
    }

    private static string Text(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => Number(e.GetString() ?? ""),
        JsonValueKind.Null or JsonValueKind.Undefined => "",
        _ => Number(e.GetRawText()),
    };

    /// <summary>D365FO's decimals without trailing zeros: "1.0000000000" is 1, "0.500000" is 0.5. Other text as it is.</summary>
    public static string Number(string s)
    {
        if (s.Length < 3 || !s.Contains('.') || !decimal.TryParse(s, System.Globalization.NumberStyles.AllowDecimalPoint | System.Globalization.NumberStyles.AllowLeadingSign,
                System.Globalization.CultureInfo.InvariantCulture, out var d)) return s;
        return d.ToString("0.##########", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Rows whose any cell holds every word of the filter text (case ignored).</summary>
    public static bool Matches(IReadOnlyList<string> cells, string[] words) =>
        words.All(w => cells.Any(c => c.Contains(w, StringComparison.OrdinalIgnoreCase)));

    public static string[] Words(string? text) => (text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>The item column of an area's rows: barcodes are [barcode, item, ...], the others [item, ...].</summary>
    public static int ItemColumn(string area) => area == "BARCODES" ? 1 : 0;
}

public sealed class SkuInquiry(SkuStore store, Func<DateTimeOffset>? clock = null)
{
    private DateTimeOffset Now => (clock ?? (() => DateTimeOffset.UtcNow))();

    // A copy's files never change once written (a new read writes new ones, with their own hash): their rows, as text
    // cells, are kept here between queries (6 Dec 2026: every search and page unzipped and parsed every file again).
    // At most RowBudget rows; the least recently used files go first.
    private const long RowBudget = 2_000_000;
    private static readonly object Gate = new();
    private static readonly Dictionary<string, (string[][] Rows, long Used)> Parsed = [];
    private static long _held, _clock;

    private async Task<string[][]> CellsAsync(string root, PartFile part, string area, CancellationToken ct)
    {
        var key = $"{root}|{area}|{part.Id}|{part.Sha256}";
        lock (Gate)
            if (Parsed.TryGetValue(key, out var hit)) { Parsed[key] = (hit.Rows, ++_clock); return hit.Rows; }
        var rows = new List<string[]>((int)Math.Min(part.Rows, 1_000_000));
        await store.ForEachRowAsync(root, part, row => rows.Add(InquiryAreas.Cells(area, row)), ct);
        var cells = rows.ToArray();
        lock (Gate)
        {
            if (!Parsed.ContainsKey(key)) { Parsed[key] = (cells, ++_clock); _held += cells.Length; }
            while (_held > RowBudget && Parsed.Count > 1)
            {
                var oldest = Parsed.Where(kv => kv.Key != key).MinBy(kv => kv.Value.Used);
                Parsed.Remove(oldest.Key);
                _held -= oldest.Value.Rows.Length;
            }
        }
        return cells;
    }

    /// <summary>One page of an area's rows matching the filters; null when the copy was never read.</summary>
    /// <remarks>Sorted by column <paramref name="sort"/> (user, 3 Dec 2026): every match is sorted, then paged - numbers as numbers, blanks last.</remarks>
    public async Task<InquiryAnswer?> QueryAsync(string resource, string company, string area, string? text, string? category, string? warehouse, int page,
        CancellationToken ct, int sort = -1, bool desc = false)
    {
        area = (area ?? "").Trim().ToUpperInvariant();
        if (!InquiryAreas.Columns.TryGetValue(area, out var columns)) throw new ArgumentException("Area is items, barcodes, variants, units or categories.");
        var root = SkuStore.Root(resource, company);
        var b = await store.ReadAsync<SkuBase>($"{root}/base.json", ct);
        if (b is null) return null;
        var wh = (warehouse ?? "").Trim().ToUpperInvariant();
        var group = wh.Length > 0 ? (await store.ScopeAsync(root, wh, ct))?.Group ?? "" : "";
        var only = group.Length > 0 ? await store.ListAsync(root, group, Now, ct) : null;
        var words = InquiryAreas.Words(text);
        var cat = (category ?? "").Trim();
        page = Math.Max(0, page);
        var size = InquiryAreas.PageSize;

        // Items of the chosen category (for the areas other than ITEMS, which carry no category).
        HashSet<ulong>? inCategory = null;
        List<CatalogItem>? catalog = null;
        if (area == "CATEGORIES" || cat.Length > 0 && area != "ITEMS")
        {
            catalog = [];
            inCategory = cat.Length > 0 ? [] : null;
            foreach (var part in b.Parts.GetValueOrDefault("ITEMS") ?? [])
                foreach (var cells in await CellsAsync(root, part, "ITEMS", ct))
                {
                    if (cells.Length == 0 || only is not null && !only.Contains(SkuStore.Key(cells[0]))) continue;
                    var c = cells.Length > 9 ? cells[9] : "";
                    if (area == "CATEGORIES") catalog.Add(new CatalogItem(cells[0], "", c));
                    if (inCategory is not null && ItemPicks.InCategory(c, cat)) inCategory.Add(SkuStore.Key(cells[0]));
                }
        }

        var rows = new List<IReadOnlyList<string>>();
        var total = 0;
        var sorting = sort >= 0 && sort < columns.Count();
        var all = sorting ? new List<IReadOnlyList<string>>() : null;
        void Take(IReadOnlyList<string> cells)
        {
            if (all is not null) { all.Add(cells); return; }
            if (total >= page * size && rows.Count < size) rows.Add(cells);
            total++;
        }

        if (area == "CATEGORIES")
        {
            foreach (var c in ItemPicks.Categories(catalog!))
            {
                var cells = new[] { c.Category, (c.Category.Split(" > ").Length).ToString(), c.Items.ToString() };
                if ((cat.Length == 0 || ItemPicks.InCategory(c.Category, cat)) && InquiryAreas.Matches(cells, words)) Take(cells);
            }
        }
        else
        {
            var col = InquiryAreas.ItemColumn(area);
            foreach (var part in b.Parts.GetValueOrDefault(area) ?? [])
                foreach (var cells in await CellsAsync(root, part, area, ct))
                {
                    if (cells.Length <= col) continue;
                    var key = SkuStore.Key(cells[col]);
                    if (only is not null && !only.Contains(key)) continue;
                    if (cat.Length > 0 && (area == "ITEMS" ? !ItemPicks.InCategory(cells.Length > 9 ? cells[9] : "", cat) : !inCategory!.Contains(key))) continue;
                    if (InquiryAreas.Matches(cells, words)) Take(cells);
                }
        }
        if (all is not null)
        {
            string Cell(IReadOnlyList<string> r) => sort < r.Count ? r[sort] ?? "" : "";
            all.Sort((x, y) =>
            {
                var a = Cell(x); var c = Cell(y);
                if (a.Length == 0 || c.Length == 0) return a.Length == c.Length ? 0 : a.Length == 0 ? 1 : -1;
                var n = decimal.TryParse(a, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var da)
                    && decimal.TryParse(c, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var dc)
                    ? da.CompareTo(dc) : Natural(a, c);
                return desc ? -n : n;
            });
            total = all.Count;
            rows = all.Skip(page * size).Take(size).ToList();
        }
        return new InquiryAnswer(area, columns, rows, total, page, size, b.BuiltAtUtc, wh, only is not null);
    }

    /// <summary>Text with numbers in order: CHP-2 before CHP-10, ignoring case.</summary>
    private static int Natural(string a, string b)
    {
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (char.IsDigit(a[i]) && char.IsDigit(b[j]))
            {
                int si = i, sj = j;
                while (i < a.Length && char.IsDigit(a[i])) i++;
                while (j < b.Length && char.IsDigit(b[j])) j++;
                var na = a[si..i].TrimStart('0'); var nb = b[sj..j].TrimStart('0');
                var d = na.Length != nb.Length ? na.Length.CompareTo(nb.Length) : string.CompareOrdinal(na, nb);
                if (d != 0) return d;
                continue;
            }
            var ch = char.ToUpperInvariant(a[i]).CompareTo(char.ToUpperInvariant(b[j]));
            if (ch != 0) return ch;
            i++; j++;
        }
        return (a.Length - i).CompareTo(b.Length - j);
    }
}
