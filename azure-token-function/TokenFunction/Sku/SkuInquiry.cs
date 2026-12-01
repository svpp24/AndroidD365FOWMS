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

    /// <summary>One page of an area's rows matching the filters; null when the copy was never read.</summary>
    public async Task<InquiryAnswer?> QueryAsync(string resource, string company, string area, string? text, string? category, string? warehouse, int page,
        CancellationToken ct)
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
                await store.ForEachRowAsync(root, part, row =>
                {
                    var cells = InquiryAreas.Cells("ITEMS", row);
                    if (cells.Length == 0 || only is not null && !only.Contains(SkuStore.Key(cells[0]))) return;
                    var c = cells.Length > 9 ? cells[9] : "";
                    if (area == "CATEGORIES") catalog.Add(new CatalogItem(cells[0], "", c));
                    if (inCategory is not null && ItemPicks.InCategory(c, cat)) inCategory.Add(SkuStore.Key(cells[0]));
                }, ct);
        }

        var rows = new List<IReadOnlyList<string>>();
        var total = 0;
        void Take(IReadOnlyList<string> cells)
        {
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
                await store.ForEachRowAsync(root, part, row =>
                {
                    var cells = InquiryAreas.Cells(area, row);
                    if (cells.Length <= col) return;
                    var key = SkuStore.Key(cells[col]);
                    if (only is not null && !only.Contains(key)) return;
                    if (cat.Length > 0 && (area == "ITEMS" ? !ItemPicks.InCategory(cells.Length > 9 ? cells[9] : "", cat) : !inCategory!.Contains(key))) return;
                    if (InquiryAreas.Matches(cells, words)) Take(cells);
                }, ct);
        }
        return new InquiryAnswer(area, columns, rows, total, page, size, b.BuiltAtUtc, wh, only is not null);
    }
}
