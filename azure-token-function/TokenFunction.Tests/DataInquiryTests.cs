// The portal's Data inquiry (Sku/SkuInquiry.cs): the item copy's rows, filtered by text, category and
// store, a page at a time.
using System.IO.Compression;
using System.Text;
using HsMobileOps.TokenFunction.Sku;
using Xunit;

namespace HsMobileOps.TokenFunction.Tests;

public class DataInquiryTests
{
    private const string D365 = "https://contoso.operations.dynamics.com", Co = "bsp";

    private static byte[] Zip(string rowsJson)
    {
        using var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true))
        using (var w = new StreamWriter(z.CreateEntry("rows.jsonl").Open(), new UTF8Encoding(false)))
            w.Write(rowsJson + "\n");
        return ms.ToArray();
    }

    private static byte[] Gzip(string text)
    {
        using var ms = new MemoryStream();
        using (var g = new GZipStream(ms, CompressionLevel.Fastest, true)) g.Write(Encoding.UTF8.GetBytes(text));
        return ms.ToArray();
    }

    private static async Task<SkuInquiry> NewAsync()
    {
        var files = new MemorySkuFiles();
        var store = new SkuStore(files);
        var root = SkuStore.Root(D365, Co);
        var parts = new Dictionary<string, List<PartFile>>();
        async Task Part(long id, string area, string rows, int n)
        {
            await files.PutAsync(SkuStore.PartPath(root, id), Zip(rows), "application/zip", default);
            parts[area] = [new PartFile(id, area, 1, 1, n, "")];
        }
        await Part(1, "ITEMS", """[["I1","Vitamin C 1000mg","EA","BOX","EA","1","0","0","1","Health > Health.Vitamins"],["I2","Paracetamol","EA","EA","EA","0","0","0","1","Health > Health.Pain"],["I3","Sunscreen","EA","EA","EA","0","0","0","1","Beauty > Beauty.Sun"]]""", 3);
        await Part(2, "BARCODES", """[["111","I1",1,"EA","","","","","0"],["222","I2",1,"EA","","","","","1"],["333","I3",1,"EA","","","","","0"]]""", 3);
        await Part(3, "UNITS", """[["I1","EA","BOX","EA",[["EA",1,0],["BOX",12,0]]]]""", 1);
        await store.WriteAsync($"{root}/base.json", new SkuBase { BuiltAtUtc = "2026-12-01T10:00:00", Parts = parts }, default);
        // S2 syncs by assortment A1, which has I2 and I3.
        var group = SkuStore.GroupOf(["A1"]);
        await store.WriteAsync($"{root}/stores.json", new SkuStores { Stores = new() { ["S2"] = ["A1"] }, Groups = new() { [group] = 2 } }, default);
        await files.PutAsync(SkuStore.ListPath(root, group), Gzip("I2\nI3\n"), "application/gzip", default);
        return new SkuInquiry(store);
    }

    [Fact]
    public async Task Items_filter_by_words_in_any_column_and_by_category_with_its_sub_categories()
    {
        var q = await NewAsync();
        var all = (await q.QueryAsync(D365, Co, "items", null, null, null, 0, default))!;
        Assert.Equal((3, 10), (all.Total, all.Columns.Count));
        Assert.Equal(["Yes", "No"], new[] { all.Rows[0][5], all.Rows[0][6] }); // batch, serial
        Assert.Equal("I1", (await q.QueryAsync(D365, Co, "ITEMS", "vitamin box", null, null, 0, default))!.Rows.Single()[0]);
        Assert.Equal(["I1", "I2"], (await q.QueryAsync(D365, Co, "items", null, "Health", null, 0, default))!.Rows.Select(r => r[0]));
    }

    [Fact]
    public async Task Other_areas_filter_by_the_category_of_their_item_and_a_store_sees_its_assortment_only()
    {
        var q = await NewAsync();
        Assert.Equal(["111", "222"], (await q.QueryAsync(D365, Co, "barcodes", null, "Health", null, 0, default))!.Rows.Select(r => r[0]));
        Assert.Equal("Yes", (await q.QueryAsync(D365, Co, "barcodes", "222", null, null, 0, default))!.Rows.Single()[8]);
        var s2 = (await q.QueryAsync(D365, Co, "barcodes", null, null, "s2", 0, default))!;
        Assert.Equal(["222", "333"], s2.Rows.Select(r => r[0]));
        Assert.True(s2.StoreByAssortment);
        Assert.Equal("EA = 1; BOX = 12", (await q.QueryAsync(D365, Co, "units", null, null, null, 0, default))!.Rows.Single()[4]);
    }

    [Fact]
    public async Task Categories_list_every_level_with_item_counts_for_the_store()
    {
        var q = await NewAsync();
        var all = (await q.QueryAsync(D365, Co, "categories", null, null, null, 0, default))!;
        Assert.Equal(["Beauty", "Beauty > Beauty.Sun", "Health", "Health > Health.Pain", "Health > Health.Vitamins"], all.Rows.Select(r => r[0]));
        Assert.Equal("2", all.Rows.Single(r => r[0] == "Health")[2]);
        var s2 = (await q.QueryAsync(D365, Co, "categories", null, "Health", "S2", 0, default))!;
        Assert.Equal(["Health", "Health > Health.Pain"], s2.Rows.Select(r => r[0]));
        await Assert.ThrowsAsync<ArgumentException>(() => q.QueryAsync(D365, Co, "orders", null, null, null, 0, default));
    }

    [Fact]
    public void Numbers_lose_trailing_zeros_and_other_text_stays()
    {
        Assert.Equal(["1", "0", "0.5", "12", "Health.Vitamins", "5023652020900", "1.5.0"],
            new[] { "1.0000000000", "0.000000", "0.500000", "12", "Health.Vitamins", "5023652020900", "1.5.0" }.Select(InquiryAreas.Number));
    }

    [Fact]
    public async Task Pages_hold_100_rows_and_the_total_counts_every_match()
    {
        var files = new MemorySkuFiles();
        var store = new SkuStore(files);
        var root = SkuStore.Root(D365, Co);
        var rows = string.Join(",", Enumerable.Range(0, 250).Select(i => $"[\"I{i:000}\",\"Item {i}\",\"EA\",\"EA\",\"EA\",\"0\",\"0\",\"0\",\"1\",\"\"]"));
        await files.PutAsync(SkuStore.PartPath(root, 9), Zip($"[{rows}]"), "application/zip", default);
        await store.WriteAsync($"{root}/base.json", new SkuBase { Parts = new() { ["ITEMS"] = [new PartFile(9, "ITEMS", 1, 1, 250, "")] } }, default);
        var p2 = (await new SkuInquiry(store).QueryAsync(D365, Co, "items", null, null, null, 2, default))!;
        Assert.Equal((250, 50, "I200"), (p2.Total, p2.Rows.Count, p2.Rows[0][0]));
        Assert.Null(await new SkuInquiry(new SkuStore(new MemorySkuFiles())).QueryAsync(D365, Co, "items", null, null, null, 0, default));
    }
}
