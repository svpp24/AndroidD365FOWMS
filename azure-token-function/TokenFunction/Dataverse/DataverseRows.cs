// The middleware's records as rows of our Dataverse tables: names (the unique key) and columns as
// powerapps/dataverse/build_solution.py defines them and test_data.py writes them.
// Counts are blind: nothing here may hold on-hand or what a worker counted.
using System.Globalization;
using System.Text.Json;
using HsMobileOps.TokenFunction.Counting;
using HsMobileOps.TokenFunction.Portal;
using HsMobileOps.TokenFunction.Users;

namespace HsMobileOps.TokenFunction.Dataverse;

public static class DataverseRows
{
    /// <summary>The tables' number columns keep 6 decimals.</summary>
    private const int Decimals = 6;
    public static readonly IReadOnlyDictionary<string, object?> Gone = new Dictionary<string, object?> { ["removed"] = true };
    /// <summary>Workers have no Removed column.</summary>
    public static readonly IReadOnlyDictionary<string, object?> NotLinked = new Dictionary<string, object?> { ["isactive"] = false };

    public static string Time(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
    public static string Cut(string s, int max) => s.Length <= max ? s : s[..max];
    /// <summary>Dataverse keeps a blank as null.</summary>
    private static string? T(string? s, int max = int.MaxValue) => string.IsNullOrWhiteSpace(s) ? null : Cut(s.Trim(), max);

    private static DataverseRow Row(string name, params (string Column, object? Value)[] values) => new(name, values.ToDictionary(v => v.Column, v => v.Value));
    private static DataverseRow StoreRow(string name, string company, string store, params (string Column, object? Value)[] values) =>
        Row(name, [("company", company), ("store", store), .. values, ("removed", false)]);

    // ---------- the item copy (Sku/): its rows are arrays, see InquiryAreas.Columns ----------

    public static string Col(JsonElement row, int i) =>
        row.ValueKind == JsonValueKind.Array && row.GetArrayLength() > i ? (row[i].ValueKind == JsonValueKind.String ? row[i].GetString() ?? "" : row[i].GetRawText()).Trim() : "";
    private static bool Flag(JsonElement row, int i) => Col(row, i) is "1" or "true";

    public static DataverseRow? Item(string company, string store, JsonElement r, Func<string, bool> hasVariants) =>
        Col(r, 0) is not { Length: > 0 } item ? null : StoreRow($"{company}|{store}|{item}", company, store, ("itemnumber", item), ("itemname", T(Col(r, 1), 250)),
            ("inventunit", T(Col(r, 2))), ("needsbatch", Flag(r, 5)), ("needsserial", Flag(r, 6)), ("hasvariants", hasVariants(item)));

    public static DataverseRow? Barcode(string company, string store, JsonElement r) =>
        Col(r, 0) is not { Length: > 0 } code || Flag(r, 8) ? null : StoreRow($"{company}|{store}|{code}", company, store, ("barcodetext", code), ("itemnumber", T(Col(r, 1))),
            ("unitid", T(Col(r, 3))), ("configid", T(Col(r, 4))), ("sizeid", T(Col(r, 5))), ("colorid", T(Col(r, 6))), ("styleid", T(Col(r, 7))));

    /// <summary>The copy has no names for variants: the name is made of its dimensions, as the portal's lists write them.</summary>
    public static DataverseRow? Variant(string company, string store, JsonElement r)
    {
        var item = Col(r, 0);
        string[] d = [Col(r, 1), Col(r, 2), Col(r, 3), Col(r, 4)];
        return item.Length == 0 || d.All(x => x.Length == 0) ? null : StoreRow($"{company}|{store}|{item}|{string.Join("|", d)}", company, store, ("itemnumber", item),
            ("configid", T(d[0])), ("sizeid", T(d[1])), ("colorid", T(d[2])), ("styleid", T(d[3])), ("variantname", T(string.Join(" · ", d.Where(x => x.Length > 0)), 250)));
    }

    /// <summary>One row per unit the item can be counted in; the inventory unit is always one of them, factor 1.</summary>
    public static IEnumerable<DataverseRow> Units(string company, string store, JsonElement r)
    {
        var (item, invent) = (Col(r, 0), Col(r, 1));
        if (item.Length == 0) yield break;
        DataverseRow Unit(string unit, decimal factor) => StoreRow($"{company}|{store}|{item}|{unit}", company, store, ("itemnumber", item), ("unitid", unit), ("factor", factor));
        if (invent.Length > 0) yield return Unit(invent, 1m);
        if (r.GetArrayLength() < 5 || r[4].ValueKind != JsonValueKind.Array) yield break;
        foreach (var u in r[4].EnumerateArray())
            if (Col(u, 0) is { Length: > 0 } unit && !unit.Equals(invent, StringComparison.OrdinalIgnoreCase)
                && decimal.TryParse(Col(u, 1), NumberStyles.Float, CultureInfo.InvariantCulture, out var f) && Math.Round(f, Decimals) is > 0 and var factor)
                yield return Unit(unit, factor);
    }

    // ---------- locations, workers, counts ----------

    public static DataverseRow Location(string company, string store, string location) =>
        StoreRow($"{company}|{store}|{location}", company, store, ("location", location));

    /// <summary>
    /// A linked account. The same user ID can be in several companies and the row is one: its stores are all of them,
    /// its rights only those it has in every one. Rights: the allowed modules (HubAdmin.Modules), comma-separated.
    /// </summary>
    public static DataverseRow Worker(string account, IReadOnlyList<HubUser> users)
    {
        var active = users.Where(LinkedAccounts.MayCount).ToList();
        static bool Has(HubUser u, string module) => u.Modules.FirstOrDefault(m => m.Module == module)?.Allowed ?? !HubAdmin.OffWithoutRow.Contains(module);
        return Row(account, ("account", account), ("username", users[0].UserId), ("fullname", T(users[0].Name, 200)),
            ("stores", T(string.Join(", ", active.SelectMany(u => u.Warehouses).Select(w => w.Trim().ToUpperInvariant()).Distinct().Order(StringComparer.Ordinal)))),
            ("rights", active.Count == 0 ? null : T(string.Join(", ", HubAdmin.Modules.Where(m => active.All(u => Has(u, m)))))),
            ("isactive", active.Count > 0));
    }

    public static DataverseRow Count(CountHeader h, IReadOnlyCollection<CountBin> bins, string state) =>
        StoreRow($"{h.Company}|{h.CountId}", h.Company, h.Store, ("countnumber", h.CountId), ("counttype", h.Type), ("description", T(h.Description, 250)),
            ("location", T(h.Location)), ("due", h.Due is { } due ? Time(due) : null), ("countstate", state), ("nobins", h.NoBins),
            ("bincount", bins.Count(b => !b.IsDeleted)), ("itemcount", h.ItemCount));

    public static DataverseRow Bin(CountHeader h, CountBin b) =>
        Row($"{h.Company}|{h.CountId}|{b.BinId}", ("company", h.Company), ("store", h.Store), ("countnumber", h.CountId), ("binid", b.BinId), ("location", T(b.Location)),
            ("description", T(b.Description, 250)), ("binstate", b.State), ("claimedby", T(b.ClaimedBy)), ("assignedto", T(b.AssignedTo)), ("recountaskedby", T(b.RecountAskedBy)),
            ("versions", b.Versions.Count), ("countedin", T(b.Latest?.Location)), ("removed", b.IsDeleted));

    public static DataverseRow CountItem(CountHeader h, string item) =>
        StoreRow($"{h.Company}|{h.CountId}|{item}", h.Company, h.Store, ("countnumber", h.CountId), ("itemnumber", item));
}

/// <summary>Microsoft accounts linked to Inventory hub users (HubUser.MicrosoftAccount).</summary>
public static class LinkedAccounts
{
    /// <summary>The same two conditions as a handheld's sign-in (AppUserServices.SignInAsync).</summary>
    public static bool MayCount(HubUser u) => u.Active && u.AllowDeviceLogin;

    /// <summary>Account (lower case) to its user in each company. An account given to two different user IDs is nobody's.</summary>
    public static Dictionary<string, List<HubUser>> Of(IEnumerable<HubUser> users) =>
        users.Where(u => !string.IsNullOrWhiteSpace(u.MicrosoftAccount)).GroupBy(u => u.MicrosoftAccount.Trim().ToLowerInvariant())
            .Where(g => g.Select(u => u.UserId.Trim().ToUpperInvariant()).Distinct().Count() == 1)
            .ToDictionary(g => g.Key, g => g.OrderBy(u => u.Company, StringComparer.Ordinal).ToList(), StringComparer.OrdinalIgnoreCase);
}
