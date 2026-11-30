// The hub's test world: memory stores, a fake D365FO (licence, export, post queue, warehouses) and a
// device registry with the setup code GOODCODE (one use) ready, as FakeCloud's D365FO used to have.
using System.Text.Json.Nodes;
using HsMobileOps.TokenFunction.Hub;

namespace HsMobileOps.TokenFunction.Tests;

internal sealed class FakeD365Hub : ID365Hub
{
    public Licence Licence { get; set; } = new(true, DateTimeOffset.FromUnixTimeSeconds(Fixture.Now).AddDays(200), 100, "Contoso", "", "");
    public bool Down { get; set; }
    public int LicenceCalls { get; private set; }
    public Dictionary<string, List<JsonObject>> Tables { get; } = [];
    public List<QueuedPosting> Queue { get; } = [];
    public List<(string Id, bool Retry, string Reason)> Actions { get; } = [];
    public Dictionary<string, Warehouse> Warehouses { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["S0104"] = new("S0104", "Main store", "SITE1"), ["S0117"] = new("S0117", "Mall store", "SITE2"),
    };

    public Task<Licence> LicenceAsync(string company, CancellationToken ct)
    {
        LicenceCalls++;
        if (Down) throw new UnavailableException("down");
        return Task.FromResult(Licence);
    }

    /// <summary>Pages of 2 rows, by RecId.</summary>
    public Task<ExportPage> ExportAsync(string table, long afterRecId, int pageSize, CancellationToken ct)
    {
        if (!Tables.TryGetValue(table, out var rows)) throw new UnavailableException($"TABLE_NOT_ALLOWED: {table}");
        var page = rows.Where(r => r["RecId"]!.GetValue<long>() > afterRecId).OrderBy(r => r["RecId"]!.GetValue<long>()).Take(2).ToList();
        var more = rows.Count(r => r["RecId"]!.GetValue<long>() > afterRecId) > page.Count;
        return Task.FromResult(new ExportPage(page.Select(r => r.DeepClone().AsObject()).ToList(), page.Count > 0 ? page[^1]["RecId"]!.GetValue<long>() : afterRecId, more));
    }

    public Task<IReadOnlyList<QueuedPosting>> PostQueueAsync(string company, string state, int top, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<QueuedPosting>>(Queue.Where(q => state == "All" || q.State == state).Take(top).ToList());

    public Task<string> PostingActionAsync(string company, string id, bool retry, string reason, CancellationToken ct)
    {
        Actions.Add((id, retry, reason));
        return Task.FromResult(Queue.Any(q => q.Id == id) ? "" : "NOT_FOUND: no such posting");
    }

    public Task<IReadOnlyDictionary<string, Warehouse>> WarehousesAsync(string company, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, Warehouse>>(Warehouses);

    public Task<JsonObject> GetLicenseAsync(string company, CancellationToken ct) =>
        Task.FromResult(new JsonObject
        {
            ["Success"] = true, ["ErrorCode"] = "", ["Message"] = "", ["LicenseKey"] = "WMSLIC1-x", ["Certificate"] = "cert", ["ServerUtcNow"] = "2027-01-15T08:00:00Z",
        });
}

internal sealed class HubWorld
{
    public HubStores Stores { get; } = HubStores.InMemory();
    public FakeD365Hub D365 { get; } = new();
    public DateTimeOffset Now { get; set; } = DateTimeOffset.FromUnixTimeSeconds(Fixture.Now);
    public DeviceRegistry Registry { get; }
    public WorkBook Work { get; }

    public HubWorld()
    {
        Registry = new DeviceRegistry(Stores, D365, () => Now);
        Work = new WorkBook(Stores, Registry, () => Now);
        SetCode("GOODCODE", 1);
    }

    /// <summary>A setup code with this text and this many uses, as if made in the portal.</summary>
    public void SetCode(string code, int uses, string company = "BSP") =>
        Stores.SetupCodes.SaveAsync(HubStores.CodePk, code, new SetupCode
        {
            Id = code, Label = "Handhelds", Company = company, CodeHash = DeviceRegistry.HashOf(code), ExpiresUtc = Now.AddDays(7), MaxUses = uses, Created = Now,
        }, default).GetAwaiter().GetResult();

    public void Deactivate(string deviceId) => Registry.SetActiveAsync(deviceId, false, default).GetAwaiter().GetResult();
}
