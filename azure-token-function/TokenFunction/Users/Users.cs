// Hub users in the middleware. Since middleware v2 (docs/middleware-v2.md, 30 Nov 2026) the
// middleware is their master: imported once from D365FO (/admin/import), then edited in the portal
// (Portal/HubAdmin.cs). Handhelds (Hub/AppApi.cs) and the portal sign in with the same user ID and
// PIN; wrong PINs lock the user ID for both (5 wrong, 15 minutes). SyncAsync, D365FO's old push,
// is kept only for tests and tools - /api/sync/users refuses pushes now.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure;
using Azure.Data.Tables;

namespace HsMobileOps.TokenFunction.Users;

public sealed class HubUser
{
    public string Company { get; set; } = "";
    public string UserId { get; set; } = "";
    public string Name { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public string PasswordSalt { get; set; } = "";
    public int HashIterations { get; set; }
    public bool Active { get; set; }
    public bool MustChangePassword { get; set; }
    public bool CycleCountSupervisor { get; set; }
    public bool PortalAccess { get; set; }
    public bool PortalAdmin { get; set; }
    public string DefaultWarehouse { get; set; } = "";
    public List<string> Warehouses { get; set; } = [];
    public List<ModuleRight> Modules { get; set; } = [];
    public DateTimeOffset Received { get; set; }
    // Since 30 Nov 2026 the hub is the master of users (docs/middleware-v2.md): the rest of HSMobileOpsUser.
    public string PersonnelNumber { get; set; } = "";
    public bool IsSupervisor { get; set; }
    public bool ExternalCounter { get; set; }
    public string CounterTeam { get; set; } = "";
    /// <summary>The handheld menu (HubMenu); blank = the company's default menu.</summary>
    public string MenuId { get; set; } = "";
    public decimal MaxOverPercent { get; set; }
    public decimal MaxOverQty { get; set; }
    /// <summary>The site of each warehouse in Warehouses (HSMobileOpsUserWarehouse.SiteId).</summary>
    public Dictionary<string, string> Sites { get; set; } = [];
    public DateTimeOffset Modified { get; set; }
    public string ModifiedBy { get; set; } = "";
}

public sealed class ModuleRight
{
    public string Module { get; set; } = "";
    public bool Allowed { get; set; }
}

/// <summary>Wrong PINs, kept by the middleware per user ID (the same rule as D365FO: 5 wrong, 15 minutes).</summary>
public sealed class SignInState
{
    public int FailedAttempts { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
    public DateTimeOffset? LastSignIn { get; set; }
}

/// <summary>A portal user after sign-in: the companies they may use, and in each their stores (or all).</summary>
public sealed record PortalUser(string UserId, string Name, string DefaultCompany, IReadOnlyDictionary<string, PortalCompany> Companies);

public sealed record PortalCompany(bool Admin, IReadOnlyList<string> Stores);

public interface IUserStore
{
    Task UpsertAsync(IReadOnlyList<HubUser> users, CancellationToken ct);
    /// <summary>Drops the company's users whose ID is not in <paramref name="keep"/>; answers how many.</summary>
    Task<int> RemoveMissingAsync(string company, IReadOnlySet<string> keep, CancellationToken ct);
    /// <summary>The user ID in every company that has it.</summary>
    Task<IReadOnlyList<HubUser>> FindAsync(string userId, CancellationToken ct);
    Task<IReadOnlyList<HubUser>> ListAsync(string company, CancellationToken ct);
    Task<SignInState> GetStateAsync(string userId, CancellationToken ct);
    Task SaveStateAsync(string userId, SignInState state, CancellationToken ct);
    Task<DateTimeOffset?> LastReceivedAsync(CancellationToken ct);
}

public sealed class UserDirectory(IUserStore store, Func<DateTimeOffset>? clock = null)
{
    public const int MaxFailedAttempts = 5;
    public static readonly TimeSpan Lockout = TimeSpan.FromMinutes(15);
    private const int HashLength = 32;
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);

    /// <summary>PBKDF2 exactly as HSMobileOpsPassword::hash: Rfc2898DeriveBytes(password, salt, iterations), SHA-1, 32 bytes, base64.</summary>
    public static string Hash(string pin, string saltBase64, int iterations)
    {
        if (pin.Length == 0 || saltBase64.Length == 0 || iterations <= 0) return "";
#pragma warning disable SYSLIB0060 // the stored hashes were made with the SHA-1 default; matching them needs the same
        using var derive = new Rfc2898DeriveBytes(pin, Convert.FromBase64String(saltBase64), iterations);
#pragma warning restore SYSLIB0060
        return Convert.ToBase64String(derive.GetBytes(HashLength));
    }

    public static bool Verify(string pin, HubUser u)
    {
        if (u.PasswordHash.Length == 0 || u.PasswordSalt.Length == 0) return false;
        string candidate;
        try
        {
            candidate = Hash(pin, u.PasswordSalt, u.HashIterations);
        }
        catch (FormatException)
        {
            return false;
        }
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(candidate), Encoding.ASCII.GetBytes(u.PasswordHash));
    }

    /// <summary>
    /// A push from D365FO. Answers (stored, removed). Users in AllUserIds but not in Users are left as
    /// they are (they didn't change); users missing from AllUserIds are dropped.
    /// </summary>
    public async Task<(int Stored, int Removed)> SyncAsync(JsonObject body, CancellationToken ct)
    {
        var company = (body["Company"]?.ToString() ?? "").Trim().ToUpperInvariant();
        if (company.Length == 0) throw new ArgumentException("Company is required.");
        var users = (body["Users"] as JsonArray ?? []).Select(n =>
        {
            var u = n.Deserialize<HubUser>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new ArgumentException("Bad user.");
            u.Company = company;
            u.UserId = u.UserId.Trim();
            u.Warehouses = u.Warehouses.Select(w => w.Trim().ToUpperInvariant()).Where(w => w.Length > 0).Distinct().ToList();
            u.DefaultWarehouse = u.DefaultWarehouse.Trim().ToUpperInvariant();
            if (u.PortalAdmin) u.PortalAccess = true;
            u.Received = _clock();
            return u;
        }).Where(u => u.UserId.Length > 0).ToList();
        await store.UpsertAsync(users, ct);
        var removed = 0;
        if (body["AllUserIds"] is JsonArray all)
            removed = await store.RemoveMissingAsync(company, all.Select(x => x!.ToString().Trim().ToUpperInvariant()).ToHashSet(), ct);
        return (users.Count, removed);
    }

    public sealed record SignInResult(PortalUser? User, string ErrorCode, string Message);

    /// <summary>
    /// Portal sign-in with the Hub user ID and PIN. One sign-in covers every company where that ID
    /// has Portal access and the PIN matches. Wrong PINs count across companies; 5 lock the ID for 15 minutes.
    /// </summary>
    public async Task<SignInResult> SignInAsync(string userId, string pin, CancellationToken ct)
    {
        var id = (userId ?? "").Trim();
        if (id.Length == 0 || string.IsNullOrEmpty(pin)) return new(null, "INVALID_CREDENTIALS", "Enter your user ID and PIN.");
        var now = _clock();
        var state = await store.GetStateAsync(id, ct);
        if (state.LockedUntil > now)
            return new(null, "LOCKED_OUT", $"Too many wrong PINs. Try again after {state.LockedUntil:HH:mm} UTC, or ask an admin to unlock you.");

        var all = await store.FindAsync(id, ct);
        var matched = all.Where(u => u.Active && Verify(pin, u)).ToList();
        if (matched.Count == 0)
        {
            state.FailedAttempts++;
            if (state.FailedAttempts >= MaxFailedAttempts) { state.LockedUntil = now + Lockout; state.FailedAttempts = 0; }
            await store.SaveStateAsync(id, state, ct);
            // Wrong ID and wrong PIN are one message: telling them apart tells someone which IDs exist.
            return new(null, state.LockedUntil > now ? "LOCKED_OUT" : "INVALID_CREDENTIALS",
                state.LockedUntil > now ? "Too many wrong PINs. Try again in 15 minutes." : "That user ID and PIN do not match.");
        }
        state.FailedAttempts = 0;
        state.LockedUntil = null;
        var portal = matched.Where(u => u.PortalAccess).ToList();
        if (portal.Count == 0)
        {
            await store.SaveStateAsync(id, state, ct);
            return new(null, "NO_PORTAL_ACCESS", "This user does not have portal access. Ask your administrator to tick Portal access on your Hub user.");
        }
        if (portal.All(u => u.MustChangePassword))
        {
            await store.SaveStateAsync(id, state, ct);
            return new(null, "MUST_CHANGE_PIN", "Your PIN must be changed. Change it on a handheld first, then sign in here.");
        }
        state.LastSignIn = now;
        await store.SaveStateAsync(id, state, ct);
        var companies = portal.Where(u => !u.MustChangePassword).ToDictionary(u => u.Company,
            u => new PortalCompany(u.PortalAdmin, u.PortalAdmin ? ["*"] : u.Warehouses));
        var first = portal.First(u => companies.ContainsKey(u.Company));
        return new(new PortalUser(first.UserId, first.Name, first.Company, companies), "", "");
    }

    /// <summary>
    /// A signed-in portal user as they are now (re-read on every portal call): Portal access taken
    /// away, a deactivation or a forced PIN change in D365FO ends the portal session at the next push.
    /// </summary>
    public async Task<PortalUser?> CurrentAsync(string userId, CancellationToken ct)
    {
        var portal = (await store.FindAsync(userId.Trim(), ct)).Where(u => u.Active && u.PortalAccess && !u.MustChangePassword).ToList();
        if (portal.Count == 0) return null;
        return new PortalUser(portal[0].UserId, portal[0].Name, portal[0].Company,
            portal.ToDictionary(u => u.Company, u => new PortalCompany(u.PortalAdmin, u.PortalAdmin ? ["*"] : u.Warehouses)));
    }

    public async Task UnlockAsync(string userId, CancellationToken ct)
    {
        var s = await store.GetStateAsync(userId.Trim(), ct);
        s.FailedAttempts = 0;
        s.LockedUntil = null;
        await store.SaveStateAsync(userId.Trim(), s, ct);
    }

    /// <summary>The user in one company, or null.</summary>
    public async Task<HubUser?> GetAsync(string company, string userId, CancellationToken ct) =>
        (await store.FindAsync(userId.Trim(), ct)).FirstOrDefault(u => u.Company == company.Trim().ToUpperInvariant());

    public Task SaveAsync(HubUser user, CancellationToken ct)
    {
        user.Company = user.Company.Trim().ToUpperInvariant();
        user.UserId = user.UserId.Trim();
        return store.UpsertAsync([user], ct);
    }

    public Task SaveStateAsync(string userId, SignInState state, CancellationToken ct) => store.SaveStateAsync(userId.Trim(), state, ct);

    /// <summary>A wrong PIN (handheld or portal): 5 lock the user ID for 15 minutes. Answers the state after it.</summary>
    public async Task<SignInState> RecordFailureAsync(string userId, CancellationToken ct)
    {
        var state = await store.GetStateAsync(userId.Trim(), ct);
        state.FailedAttempts++;
        if (state.FailedAttempts >= MaxFailedAttempts) { state.LockedUntil = _clock() + Lockout; state.FailedAttempts = 0; }
        await store.SaveStateAsync(userId.Trim(), state, ct);
        return state;
    }

    /// <summary>A new PIN as HSMobileOpsPassword sets one: a fresh 16-byte salt, 120000 iterations.</summary>
    public static void SetPin(HubUser user, string pin)
    {
        user.PasswordSalt = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        user.HashIterations = DefaultIterations;
        user.PasswordHash = Hash(pin, user.PasswordSalt, user.HashIterations);
    }

    public const int DefaultIterations = 120_000;

    /// <summary>HSMobileOpsPassword::policyFailure: digits only, 3 to 128. Blank when fine.</summary>
    public static string PinProblem(string pin) =>
        pin.Length < 3 ? "The PIN must be at least 3 characters"
        : pin.Length > 128 ? "The PIN must be at most 128 characters"
        : !pin.All(char.IsAsciiDigit) ? "The PIN must be digits only"
        : "";

    public Task<IReadOnlyList<HubUser>> ListAsync(string company, CancellationToken ct) => store.ListAsync(company.ToUpperInvariant(), ct);
    public Task<SignInState> StateAsync(string userId, CancellationToken ct) => store.GetStateAsync(userId.Trim(), ct);
    public Task<DateTimeOffset?> LastReceivedAsync(CancellationToken ct) => store.LastReceivedAsync(ct);

    /// <summary>The push key D365FO sends (X-HSMO-Push-Key) against PUSH_KEY, in constant time.</summary>
    public static bool PushKeyMatches(string? sent, string? expected) =>
        !string.IsNullOrEmpty(expected) && !string.IsNullOrEmpty(sent)
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(sent), Encoding.UTF8.GetBytes(expected));
}

public sealed class MemoryUserStore : IUserStore
{
    private readonly Dictionary<(string, string), HubUser> _users = [];
    private readonly Dictionary<string, SignInState> _state = new(StringComparer.OrdinalIgnoreCase);

    public Task UpsertAsync(IReadOnlyList<HubUser> users, CancellationToken ct)
    {
        foreach (var u in users) _users[(u.Company, u.UserId.ToUpperInvariant())] = u;
        return Task.CompletedTask;
    }

    public Task<int> RemoveMissingAsync(string company, IReadOnlySet<string> keep, CancellationToken ct)
    {
        var gone = _users.Keys.Where(k => k.Item1 == company && !keep.Contains(k.Item2)).ToList();
        gone.ForEach(k => _users.Remove(k));
        return Task.FromResult(gone.Count);
    }

    public Task<IReadOnlyList<HubUser>> FindAsync(string userId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<HubUser>>(_users.Where(k => k.Key.Item2 == userId.ToUpperInvariant()).Select(k => k.Value).ToList());

    public Task<IReadOnlyList<HubUser>> ListAsync(string company, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<HubUser>>(_users.Values.Where(u => u.Company == company).ToList());

    public Task<SignInState> GetStateAsync(string userId, CancellationToken ct) => Task.FromResult(_state.GetValueOrDefault(userId) ?? new SignInState());
    public Task SaveStateAsync(string userId, SignInState state, CancellationToken ct) { _state[userId] = state; return Task.CompletedTask; }
    public Task<DateTimeOffset?> LastReceivedAsync(CancellationToken ct) => Task.FromResult(_users.Count == 0 ? (DateTimeOffset?)null : _users.Values.Max(u => u.Received));
}

/// <summary>
/// HsmoUsers (PK company, RK user ID upper-case, the user as JSON) and HsmoUserSignIn (PK "S",
/// RK user ID, the wrong-PIN count) in the Function App's storage account.
/// </summary>
public sealed class TableUserStore : IUserStore
{
    private readonly TableClient _users, _state;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = null };

    public TableUserStore(TableServiceClient service)
    {
        _users = service.GetTableClient("HsmoUsers");
        _state = service.GetTableClient("HsmoUserSignIn");
        _users.CreateIfNotExists();
        _state.CreateIfNotExists();
    }

    public async Task UpsertAsync(IReadOnlyList<HubUser> users, CancellationToken ct)
    {
        foreach (var g in users.GroupBy(u => u.Company))
            foreach (var batch in g.Chunk(100))
                await _users.SubmitTransactionAsync(batch.Select(u => new TableTransactionAction(TableTransactionActionType.UpsertReplace,
                    new TableEntity(u.Company, u.UserId.ToUpperInvariant()) { ["Json"] = JsonSerializer.Serialize(u, Json), ["Received"] = u.Received })), ct);
    }

    public async Task<int> RemoveMissingAsync(string company, IReadOnlySet<string> keep, CancellationToken ct)
    {
        var gone = new List<TableEntity>();
        await foreach (var e in _users.QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"PartitionKey eq {company}"), select: ["PartitionKey", "RowKey"], cancellationToken: ct))
            if (!keep.Contains(e.RowKey)) gone.Add(e);
        foreach (var batch in gone.Chunk(100))
            await _users.SubmitTransactionAsync(batch.Select(e => new TableTransactionAction(TableTransactionActionType.Delete, e, ETag.All)), ct);
        return gone.Count;
    }

    public async Task<IReadOnlyList<HubUser>> FindAsync(string userId, CancellationToken ct)
    {
        var list = new List<HubUser>();
        await foreach (var e in _users.QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"RowKey eq {userId.ToUpperInvariant()}"), cancellationToken: ct))
            list.Add(JsonSerializer.Deserialize<HubUser>(e.GetString("Json"), Json)!);
        return list;
    }

    public async Task<IReadOnlyList<HubUser>> ListAsync(string company, CancellationToken ct)
    {
        var list = new List<HubUser>();
        await foreach (var e in _users.QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"PartitionKey eq {company}"), cancellationToken: ct))
            list.Add(JsonSerializer.Deserialize<HubUser>(e.GetString("Json"), Json)!);
        return list;
    }

    public async Task<SignInState> GetStateAsync(string userId, CancellationToken ct)
    {
        var r = await _state.GetEntityIfExistsAsync<TableEntity>("S", userId.ToUpperInvariant(), cancellationToken: ct);
        return r.HasValue ? JsonSerializer.Deserialize<SignInState>(r.Value!.GetString("Json"), Json)! : new SignInState();
    }

    public async Task SaveStateAsync(string userId, SignInState state, CancellationToken ct) =>
        await _state.UpsertEntityAsync(new TableEntity("S", userId.ToUpperInvariant()) { ["Json"] = JsonSerializer.Serialize(state, Json) }, TableUpdateMode.Replace, ct);

    public async Task<DateTimeOffset?> LastReceivedAsync(CancellationToken ct)
    {
        DateTimeOffset? last = null;
        await foreach (var e in _users.QueryAsync<TableEntity>(select: ["Received"], cancellationToken: ct))
            if (e.GetDateTimeOffset("Received") is { } r && (last is null || r > last)) last = r;
        return last;
    }
}
