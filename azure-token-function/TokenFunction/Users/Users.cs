// Hub users in the middleware. Since middleware v2 (docs/middleware-v2.md, 30 Nov 2026) the
// middleware is their master: edited in the portal (Portal/HubAdmin.cs). Handhelds (Hub/AppApi.cs)
// and the portal sign in with the same user ID and PIN; wrong PINs lock the user ID for both
// (5 wrong, 15 minutes).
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
    /// <summary>"SHA256" (PBKDF2-HMAC-SHA256, from 13 Dec 2026); blank = the older SHA-1 hashes, made again at the next sign-in.</summary>
    public string HashAlgorithm { get; set; } = "";
    public bool Active { get; set; }
    public bool MustChangePassword { get; set; }
    /// <summary>Portal: every store, the counting pages and the admin pages.</summary>
    public bool PortalAdmin { get; set; }
    /// <summary>Portal: signs in and sees the counting pages for their stores (user, 2 Dec 2026 - replaces Portal access).</summary>
    public bool CountSupervisor { get; set; }
    /// <summary>May sign in on handhelds (user, 2 Dec 2026). Off until an admin ticks it, existing users too.</summary>
    public bool AllowDeviceLogin { get; set; }
    /// <summary>
    /// Before 2 Dec 2026: Portal access. Now read from old rows only - true makes the user a count supervisor
    /// (what portal access without admin gave) - and never written (false is left out).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool PortalAccess { get => false; set { if (value) CountSupervisor = true; } }
    /// <summary>May sign in to the portal: a count supervisor or a portal admin.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasPortal => PortalAdmin || CountSupervisor;
    /// <summary>May post count journals from the portal (user, 2 Dec 2026) - when D365FO's Inventory hub parameters allow it for the count type.</summary>
    public bool CanPostJournals { get; set; }
    public string DefaultWarehouse { get; set; } = "";
    public List<string> Warehouses { get; set; } = [];
    public List<ModuleRight> Modules { get; set; } = [];
    public DateTimeOffset Received { get; set; }
    // Since 30 Nov 2026 the hub is the master of users (docs/middleware-v2.md): the rest of HSMobileOpsUser.
    public string PersonnelNumber { get; set; } = "";
    /// <summary>The Microsoft sign-in name (UPN) this user counts with in Power Apps; blank: not linked (Dataverse/LinkedAccounts).</summary>
    public string MicrosoftAccount { get; set; } = "";
    public bool IsSupervisor { get; set; }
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
    /// <summary>Portal MFA: the authenticator secret, sealed (Totp.Seal); blank = not set up.</summary>
    public string TotpSecret { get; set; } = "";
    /// <summary>A secret shown at set-up and not yet confirmed with a code.</summary>
    public string TotpPending { get; set; } = "";
    /// <summary>The last code's step: a code is accepted once.</summary>
    public long TotpLastStep { get; set; }
    /// <summary>The global admin's: which PORTAL_ADMIN_HASH the secret was set up under (setting a new password starts again).</summary>
    public string TotpBinding { get; set; } = "";
    /// <summary>
    /// Recovery codes (user, 13 Dec 2026: "yes add recovery codes"): the way in when the phone is lost. Only a
    /// keyed hash of each unused code is kept (UserDirectory.RecoveryHash); a code is taken out when it is used.
    /// </summary>
    public List<string> RecoveryCodes { get; set; } = [];
    /// <summary>The one-time offer to create recovery codes was shown (users who set up MFA before they existed).</summary>
    public bool RecoveryOffered { get; set; }
    /// <summary>
    /// Wrong MFA codes (6-digit or recovery) in a row, across sign-ins (user, 13 Dec 2026). Kept apart from
    /// FailedAttempts because a right password resets that one: someone with the password could otherwise try
    /// codes for ever, 4 at a time. Reset only by a right code, an admin's Unlock or Reset authenticator.
    /// </summary>
    public int MfaFailedAttempts { get; set; }
}

/// <summary>A portal user after sign-in: the companies they may use, and in each their stores (or all).</summary>
public sealed record PortalUser(string UserId, string Name, string DefaultCompany, IReadOnlyDictionary<string, PortalCompany> Companies);

/// <summary>A portal user's access in one company; CanPost: may post count journals (Users page, "Can post journals").</summary>
public sealed record PortalCompany(bool Admin, IReadOnlyList<string> Stores, bool CanPost = false, bool CountSupervisor = false)
{
    /// <summary>The counting pages (counts, review, counters, log, cycle-count items): portal admins and count supervisors.</summary>
    public bool Counting => Admin || CountSupervisor;
}

public interface IUserStore
{
    Task UpsertAsync(IReadOnlyList<HubUser> users, CancellationToken ct);
    /// <summary>Drops the company's users whose ID is not in <paramref name="keep"/>; answers how many.</summary>
    Task<int> RemoveMissingAsync(string company, IReadOnlySet<string> keep, CancellationToken ct);
    /// <summary>The user ID in every company that has it.</summary>
    Task<IReadOnlyList<HubUser>> FindAsync(string userId, CancellationToken ct);
    Task<IReadOnlyList<HubUser>> ListAsync(string company, CancellationToken ct);
    Task<SignInState> GetStateAsync(string userId, CancellationToken ct);
    /// <summary>Every user's sign-in state by user ID (upper-case), one read (portal Users list: one read per user took 50 s for 5,000).</summary>
    Task<IReadOnlyDictionary<string, SignInState>> AllStatesAsync(CancellationToken ct);
    Task SaveStateAsync(string userId, SignInState state, CancellationToken ct);
}

public sealed class UserDirectory(IUserStore store, Func<DateTimeOffset>? clock = null, string? globalAdminHash = null, byte[]? mfaKey = null)
{
    // ---------- portal MFA (user, 13 Dec 2026: authenticator app) ----------

    /// <summary>On when the middleware has its key (SESSION_KEY); every portal sign-in then needs a code.</summary>
    public bool MfaOn => mfaKey is { Length: 32 };
    public const string MfaIssuer = "Inventory hub";

    private string Binding(string userId) => IsGlobalAdmin(userId.Trim())
        ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(globalAdminHash ?? "")))[..16] : "";

    /// <summary>Has this user ID an authenticator set up?</summary>
    public async Task<bool> MfaReadyAsync(string userId, CancellationToken ct)
    {
        var s = await store.GetStateAsync(userId.Trim(), ct);
        return s.TotpSecret.Length > 0 && s.TotpBinding == Binding(userId);
    }

    /// <summary>A new secret for set-up (kept pending until a code from it is entered): the QR text and the key to type.</summary>
    public async Task<(string Key, string Uri)> StartMfaSetupAsync(string userId, CancellationToken ct)
    {
        var secret = Totp.NewSecret();
        var s = await store.GetStateAsync(userId.Trim(), ct);
        s.TotpPending = Totp.Seal(mfaKey!, secret);
        await store.SaveStateAsync(userId.Trim(), s, ct);
        return (Totp.Base32(secret), Totp.Uri(MfaIssuer, userId.Trim().ToUpperInvariant(), secret));
    }

    /// <summary>
    /// Checks a code: against the set-up secret, or the pending one (which it then confirms). A code is
    /// accepted once. A wrong code counts towards the lock-out as a wrong password does.
    /// </summary>
    public async Task<bool> VerifyMfaAsync(string userId, string code, CancellationToken ct) => (await CheckMfaAsync(userId, code, false, ct)).Ok;

    /// <summary>
    /// A checked code. ByRecoveryCode: a recovery code was used up (RecoveryCodesLeft are left). SetUpNow: this
    /// code confirmed a first set-up. OfferRecoveryCodes: set up, but no recovery codes left (never created, or all used).
    /// </summary>
    public sealed record MfaResult(bool Ok, bool ByRecoveryCode = false, bool SetUpNow = false, int RecoveryCodesLeft = 0, bool OfferRecoveryCodes = false);

    /// <summary>
    /// <see cref="VerifyMfaAsync"/>, and with <paramref name="allowRecovery"/> a recovery code in place of the
    /// 6-digit code once an authenticator is set up (user, 13 Dec 2026). A recovery code works once; a wrong
    /// one counts towards the lock-out as a wrong 6-digit code does.
    /// </summary>
    public async Task<MfaResult> CheckMfaAsync(string userId, string code, bool allowRecovery, CancellationToken ct)
    {
        var id = userId.Trim();
        var s = await store.GetStateAsync(id, ct);
        var ready = s.TotpSecret.Length > 0 && s.TotpBinding == Binding(id);
        if (allowRecovery && ready && NormalizeRecoveryCode(code) is { } recovery)
        {
            var wanted = Encoding.ASCII.GetBytes(RecoveryHash(recovery));
            string? hit = null;
            // Every stored code is compared, in fixed time, so the time taken says nothing about which matched.
            foreach (var h in s.RecoveryCodes)
                if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(h), wanted)) hit = h;
            if (hit is null)
            {
                await RecordMfaFailureAsync(id, ct);
                return new(false);
            }
            s.RecoveryCodes.Remove(hit);
            s.FailedAttempts = 0;
            s.MfaFailedAttempts = 0;
            s.LockedUntil = null;
            s.LastSignIn = _clock();
            await store.SaveStateAsync(id, s, ct);
            return new(true, ByRecoveryCode: true, RecoveryCodesLeft: s.RecoveryCodes.Count);
        }
        var secret = Totp.Open(mfaKey!, ready ? s.TotpSecret : s.TotpPending);
        var step = secret is null ? null : Totp.Match(secret, code, _clock());
        if (step is null || step <= s.TotpLastStep)
        {
            await RecordMfaFailureAsync(id, ct);
            return new(false);
        }
        if (!ready)
        {
            s.TotpSecret = s.TotpPending;
            s.TotpBinding = Binding(id);
            s.RecoveryCodes = [];
        }
        // Offered at every sign-in while the user has no codes (user, 13 Dec 2026: "keep offering recovery codes"),
        // so a missed or closed offer - or the last code used up - comes back until codes exist.
        var offer = ready && s.RecoveryCodes.Count == 0;
        s.TotpPending = "";
        s.TotpLastStep = step.Value;
        s.FailedAttempts = 0;
        s.MfaFailedAttempts = 0;
        s.LockedUntil = null;
        s.LastSignIn = _clock();
        await store.SaveStateAsync(id, s, ct);
        return new(true, SetUpNow: !ready, RecoveryCodesLeft: s.RecoveryCodes.Count, OfferRecoveryCodes: offer);
    }

    /// <summary>
    /// A signed-in user's new phone (user, 13 Dec 2026): a confirmed code from the new key (StartMfaSetupAsync) replaces
    /// the set-up secret. Until then the old one keeps working, so leaving half way locks nobody out.
    /// </summary>
    public async Task<bool> ConfirmNewAuthenticatorAsync(string userId, string code, CancellationToken ct)
    {
        var id = userId.Trim();
        var s = await store.GetStateAsync(id, ct);
        var secret = s.TotpPending.Length > 0 ? Totp.Open(mfaKey!, s.TotpPending) : null;
        // The last-step rule is the old key's: a new key's first code is new by definition.
        var step = secret is null ? null : Totp.Match(secret, code, _clock());
        if (step is null)
        {
            await RecordMfaFailureAsync(id, ct);
            return false;
        }
        s.TotpSecret = s.TotpPending;
        s.TotpBinding = Binding(id);
        s.TotpPending = "";
        s.TotpLastStep = step.Value;
        s.FailedAttempts = 0;
        s.MfaFailedAttempts = 0;
        s.LockedUntil = null;
        await store.SaveStateAsync(id, s, ct);
        return true;
    }

    /// <summary>An admin's reset (lost phone): the user sets up an authenticator again at the next sign-in. Recovery codes go too.</summary>
    public async Task ResetMfaAsync(string userId, CancellationToken ct)
    {
        var s = await store.GetStateAsync(userId.Trim(), ct);
        s.TotpSecret = ""; s.TotpPending = ""; s.TotpBinding = "";
        s.RecoveryCodes = []; s.RecoveryOffered = false; s.MfaFailedAttempts = 0;
        await store.SaveStateAsync(userId.Trim(), s, ct);
    }

    // ---------- recovery codes (user, 13 Dec 2026) ----------

    public const int RecoveryCodeCount = 10, RecoveryCodeLength = 10;
    /// <summary>Letters and digits that can't be mistaken for each other (no 0/O, 1/I/L).</summary>
    public const string RecoveryAlphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

    /// <summary>A new code shown as XXXXX-XXXXX (31^10, about 49 bits: guessing is stopped by the lock-out long before).</summary>
    public static string NewRecoveryCode()
    {
        var c = new char[RecoveryCodeLength];
        for (var i = 0; i < c.Length; i++) c[i] = RecoveryAlphabet[RandomNumberGenerator.GetInt32(RecoveryAlphabet.Length)];
        return new string(c, 0, 5) + "-" + new string(c, 5, 5);
    }

    /// <summary>A recovery code as typed (with or without the dash or spaces, any case), or null when it can't be one.</summary>
    public static string? NormalizeRecoveryCode(string? typed)
    {
        var s = new string((typed ?? "").Where(ch => ch != '-' && !char.IsWhiteSpace(ch)).ToArray()).ToUpperInvariant();
        return s.Length == RecoveryCodeLength && s.All(RecoveryAlphabet.Contains) ? s : null;
    }

    /// <summary>
    /// What is kept of a code: HMAC-SHA256 under the MFA key (from SESSION_KEY, as the sealed authenticator secrets are).
    /// The codes are random, so a slow password hash adds nothing; the key means a copy of the table alone can't test guesses.
    /// </summary>
    private string RecoveryHash(string normalized) => Convert.ToBase64String(HMACSHA256.HashData(mfaKey!, Encoding.ASCII.GetBytes("recovery:" + normalized)));

    /// <summary>Ten new codes, replacing any earlier ones; the plain codes are answered this once and never kept.</summary>
    public async Task<IReadOnlyList<string>> NewRecoveryCodesAsync(string userId, CancellationToken ct)
    {
        var codes = Enumerable.Range(0, RecoveryCodeCount).Select(_ => NewRecoveryCode()).ToList();
        var s = await store.GetStateAsync(userId.Trim(), ct);
        s.RecoveryCodes = codes.Select(c => RecoveryHash(NormalizeRecoveryCode(c)!)).ToList();
        s.RecoveryOffered = true;
        await store.SaveStateAsync(userId.Trim(), s, ct);
        return codes;
    }

    public async Task<int> RecoveryCodesLeftAsync(string userId, CancellationToken ct) => (await store.GetStateAsync(userId.Trim(), ct)).RecoveryCodes.Count;

    public async Task<bool> LockedAsync(string userId, CancellationToken ct) => (await store.GetStateAsync(userId.Trim(), ct)).LockedUntil > _clock();

    public const int MaxFailedAttempts = 5;
    public static readonly TimeSpan Lockout = TimeSpan.FromMinutes(15);
    private const int HashLength = 32;
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);

    /// <summary>
    /// PBKDF2, 32 bytes, base64. New passwords: HMAC-SHA256 with <see cref="DefaultIterations"/> (portal
    /// hardening, 13 Dec 2026). <paramref name="sha256"/> false only checks the older SHA-1 hashes
    /// (HSMobileOpsPassword::hash), each made again with SHA-256 when its user next signs in.
    /// </summary>
    public static string Hash(string pin, string saltBase64, int iterations, bool sha256 = true)
    {
        if (pin.Length == 0 || saltBase64.Length == 0 || iterations <= 0) return "";
        var salt = Convert.FromBase64String(saltBase64);
        return Convert.ToBase64String(sha256
            ? Rfc2898DeriveBytes.Pbkdf2(pin, salt, iterations, HashAlgorithmName.SHA256, HashLength)
            : Rfc2898DeriveBytes.Pbkdf2(pin, salt, iterations, HashAlgorithmName.SHA1, HashLength));
    }

    /// <summary>A hash older or weaker than today's: made again from the password at a successful sign-in.</summary>
    public static bool NeedsRehash(HubUser u) => u.HashAlgorithm != Sha256 || u.HashIterations < DefaultIterations;
    public const string Sha256 = "SHA256";

    /// <summary>Makes the hash again with today's settings, keeping everything else (MustChangePassword too).</summary>
    public static void Rehash(HubUser u, string pin)
    {
        var mustChange = u.MustChangePassword;
        SetPin(u, pin);
        u.MustChangePassword = mustChange;
    }

    public static bool Verify(string pin, HubUser u)
    {
        if (u.PasswordHash.Length == 0 || u.PasswordSalt.Length == 0) return false;
        string candidate;
        try
        {
            candidate = Hash(pin, u.PasswordSalt, u.HashIterations, u.HashAlgorithm == Sha256);
        }
        catch (FormatException)
        {
            return false;
        }
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(candidate), Encoding.ASCII.GetBytes(u.PasswordHash));
    }

    public sealed record SignInResult(PortalUser? User, string ErrorCode, string Message);

    /// <summary>
    /// Portal sign-in with the Hub user ID and PIN. One sign-in covers every company where that ID
    /// has Portal access and the PIN matches. Wrong PINs count across companies; 5 lock the ID for 15 minutes.
    /// </summary>
    public async Task<SignInResult> SignInAsync(string userId, string pin, CancellationToken ct)
    {
        var id = (userId ?? "").Trim();
        if (id.Length == 0 || string.IsNullOrEmpty(pin)) return new(null, "INVALID_CREDENTIALS", "Enter your user ID and password.");
        var now = _clock();
        var state = await store.GetStateAsync(id, ct);
        if (state.LockedUntil > now)
            return new(null, "LOCKED_OUT", $"Too many wrong passwords. Try again after {state.LockedUntil:HH:mm} UTC, or ask an admin to unlock you.");

        // The global admin (user, 2 Dec 2026): user ID admin, its password set per customer at setup
        // (PORTAL_ADMIN_HASH); no user record. Portal admin in every company that has users.
        if (IsGlobalAdmin(id))
        {
            if (!VerifyGlobalAdmin(pin))
            {
                state.FailedAttempts++;
                if (state.FailedAttempts >= MaxFailedAttempts) { state.LockedUntil = now + Lockout; state.FailedAttempts = 0; }
                await store.SaveStateAsync(id, state, ct);
                return new(null, state.LockedUntil > now ? "LOCKED_OUT" : "INVALID_CREDENTIALS",
                    state.LockedUntil > now ? "Too many wrong passwords. Try again in 15 minutes." : "That user ID and password do not match.");
            }
            state.FailedAttempts = 0;
            state.LockedUntil = null;
            state.LastSignIn = now;
            await store.SaveStateAsync(id, state, ct);
            return await GlobalAdminAsync(ct) is { } admin ? new(admin, "", "") : new(null, "NO_PORTAL_ACCESS", "There is no company with users yet.");
        }

        var all = await store.FindAsync(id, ct);
        var matched = all.Where(u => u.Active && Verify(pin, u)).ToList();
        if (matched.Where(NeedsRehash).ToList() is { Count: > 0 } older)
        {
            foreach (var u in older) Rehash(u, pin);
            Forget();
            await store.UpsertAsync(older, ct);
        }
        if (matched.Count == 0)
        {
            state.FailedAttempts++;
            if (state.FailedAttempts >= MaxFailedAttempts) { state.LockedUntil = now + Lockout; state.FailedAttempts = 0; }
            await store.SaveStateAsync(id, state, ct);
            // Wrong ID and wrong PIN are one message: telling them apart tells someone which IDs exist.
            return new(null, state.LockedUntil > now ? "LOCKED_OUT" : "INVALID_CREDENTIALS",
                state.LockedUntil > now ? "Too many wrong passwords. Try again in 15 minutes." : "That user ID and password do not match.");
        }
        state.FailedAttempts = 0;
        state.LockedUntil = null;
        var portal = matched.Where(u => u.HasPortal).ToList();
        if (portal.Count == 0)
        {
            await store.SaveStateAsync(id, state, ct);
            return new(null, "NO_PORTAL_ACCESS", "This user can't use the portal. Ask your administrator to make you a count supervisor or portal admin in Users.");
        }
        // Passwords replace PINs (user, 6 Dec 2026): a PIN, or any password short of the rule, signs in once to set one.
        if (portal.All(u => u.MustChangePassword) || PasswordProblem(pin).Length > 0)
        {
            await store.SaveStateAsync(id, state, ct);
            return new(null, "MUST_CHANGE_PIN", PasswordProblem(pin).Length > 0
                ? $"Passwords replace PINs. Choose a password below: {PasswordRule}."
                : "Your password must be changed. Choose a new password below.");
        }
        state.LastSignIn = now;
        await store.SaveStateAsync(id, state, ct);
        var companies = portal.Where(u => !u.MustChangePassword).ToDictionary(u => u.Company, Access);
        var first = portal.First(u => companies.ContainsKey(u.Company));
        return new(new PortalUser(first.UserId, first.Name, first.Company, companies), "", "");
    }

    /// <summary>
    /// A forced PIN change at the portal's sign-in (user, 1 Dec 2026): the current PIN is checked as a
    /// sign-in is (wrong PINs count towards the lock-out); every record of this user ID with that PIN
    /// gets the new one, and the user is signed in with it.
    /// </summary>
    public async Task<SignInResult> ChangePinAndSignInAsync(string userId, string pin, string newPin, CancellationToken ct)
    {
        var first = await SignInAsync(userId, pin, ct);
        if (first.ErrorCode != "MUST_CHANGE_PIN") return first;
        var problem = PasswordProblem(newPin);
        if (problem.Length > 0) return new(null, "POLICY", problem);
        if (newPin == pin) return new(null, "POLICY", "The new password must be different from the old one.");
        var id = userId.Trim();
        foreach (var u in (await store.FindAsync(id, ct)).Where(u => u.Active && Verify(pin, u)))
        {
            SetPin(u, newPin);
            u.MustChangePassword = false;
            u.Modified = DateTimeOffset.UtcNow;
            u.ModifiedBy = u.UserId;
            await store.UpsertAsync([u], ct);
        }
        return await SignInAsync(id, newPin, ct);
    }

    /// <summary>
    /// A signed-in portal user as they are now (re-read on every portal call): Portal access taken
    /// away, a deactivation or a forced PIN change ends the portal session at once.
    /// </summary>
    public async Task<PortalUser?> CurrentAsync(string userId, CancellationToken ct)
    {
        var key = userId.Trim().ToUpperInvariant();
        if (_current.TryGetValue(key, out var hit) && _clock() - hit.At < CurrentFor) return hit.User;
        var user = await ReadCurrentAsync(userId.Trim(), ct);
        _current[key] = (_clock(), user);
        return user;
    }

    /// <summary>
    /// How long a portal user's access is remembered between calls (user, 5 Dec 2026: "do all four" - the portal was
    /// slow). A change saved here clears it at once; one made by another instance shows within this time.
    /// </summary>
    public static readonly TimeSpan CurrentFor = TimeSpan.FromSeconds(15);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset At, PortalUser? User)> _current = new();
    private (DateTimeOffset At, IReadOnlyList<string> Rows)? _companies;

    private void Forget() { _current.Clear(); _companies = null; }

    private async Task<PortalUser?> ReadCurrentAsync(string userId, CancellationToken ct)
    {
        if (IsGlobalAdmin(userId)) return await GlobalAdminAsync(ct);
        var portal = (await store.FindAsync(userId, ct)).Where(u => u.Active && u.HasPortal && !u.MustChangePassword).ToList();
        if (portal.Count == 0) return null;
        return new PortalUser(portal[0].UserId, portal[0].Name, portal[0].Company, portal.ToDictionary(u => u.Company, Access));
    }

    private static PortalCompany Access(HubUser u) =>
        new(u.PortalAdmin, u.PortalAdmin ? ["*"] : u.Warehouses, u.CanPostJournals, u.CountSupervisor);

    // ---------- the global admin ----------

    public const string GlobalAdminId = "admin";

    /// <summary>The global admin is on when PORTAL_ADMIN_HASH is set ("iterations:salt:hash", made by setup.ps1 / set-portal-admin.ps1).</summary>
    public bool GlobalAdminConfigured => ParseGlobalAdmin() is not null;

    private bool IsGlobalAdmin(string id) => id.Equals(GlobalAdminId, StringComparison.OrdinalIgnoreCase) && GlobalAdminConfigured;

    /// <summary>PORTAL_ADMIN_HASH: "sha256:iterations:salt:hash" (set-portal-admin.ps1 from 13 Dec 2026) or the older "iterations:salt:hash" (SHA-1).</summary>
    private (int Iterations, string Salt, string Hash, bool Sha256)? ParseGlobalAdmin()
    {
        var parts = (globalAdminHash ?? "").Trim().Split(':');
        var sha256 = parts.Length == 4 && parts[0].Equals("sha256", StringComparison.OrdinalIgnoreCase);
        if (sha256) parts = parts[1..];
        return parts.Length == 3 && int.TryParse(parts[0], out var n) && n >= 1000 && parts[1].Length > 0 && parts[2].Length > 0 ? (n, parts[1], parts[2], sha256) : null;
    }

    private bool VerifyGlobalAdmin(string pin)
    {
        if (ParseGlobalAdmin() is not { } g) return false;
        string candidate;
        try { candidate = Hash(pin, g.Salt, g.Iterations, g.Sha256); }
        catch (FormatException) { return false; }
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(candidate), Encoding.ASCII.GetBytes(g.Hash));
    }

    /// <summary>The global admin: portal admin, count supervisor and may post, in every company that has users.</summary>
    private async Task<PortalUser?> GlobalAdminAsync(CancellationToken ct)
    {
        var companies = (await CompaniesAsync(ct)).Order(StringComparer.Ordinal).ToList();
        if (companies.Count == 0) return null;
        return new PortalUser(GlobalAdminId, "Global admin", companies[0],
            companies.ToDictionary(c => c, _ => new PortalCompany(true, ["*"], true, true)));
    }

    public async Task UnlockAsync(string userId, CancellationToken ct)
    {
        Forget();
        var s = await store.GetStateAsync(userId.Trim(), ct);
        s.FailedAttempts = 0;
        s.MfaFailedAttempts = 0;
        s.LockedUntil = null;
        await store.SaveStateAsync(userId.Trim(), s, ct);
    }

    /// <summary>The user in one company, or null.</summary>
    public async Task<HubUser?> GetAsync(string company, string userId, CancellationToken ct) =>
        (await store.FindAsync(userId.Trim(), ct)).FirstOrDefault(u => u.Company == company.Trim().ToUpperInvariant());

    public Task SaveAsync(HubUser user, CancellationToken ct)
    {
        Forget();
        user.Company = user.Company.Trim().ToUpperInvariant();
        user.UserId = user.UserId.Trim();
        return store.UpsertAsync([user], ct);
    }

    public Task SaveStateAsync(string userId, SignInState state, CancellationToken ct) => store.SaveStateAsync(userId.Trim(), state, ct);

    /// <summary>
    /// A wrong MFA code: 5 in a row lock the user ID for 15 minutes, as wrong passwords do, but counted on their own so
    /// a right password in between does not start the count again. The count starts again after a lock-out.
    /// </summary>
    public async Task<SignInState> RecordMfaFailureAsync(string userId, CancellationToken ct)
    {
        var state = await store.GetStateAsync(userId.Trim(), ct);
        state.MfaFailedAttempts++;
        if (state.MfaFailedAttempts >= MaxFailedAttempts) { state.LockedUntil = _clock() + Lockout; state.MfaFailedAttempts = 0; }
        await store.SaveStateAsync(userId.Trim(), state, ct);
        return state;
    }

    /// <summary>A wrong PIN (handheld or portal): 5 lock the user ID for 15 minutes. Answers the state after it.</summary>
    public async Task<SignInState> RecordFailureAsync(string userId, CancellationToken ct)
    {
        var state = await store.GetStateAsync(userId.Trim(), ct);
        state.FailedAttempts++;
        if (state.FailedAttempts >= MaxFailedAttempts) { state.LockedUntil = _clock() + Lockout; state.FailedAttempts = 0; }
        await store.SaveStateAsync(userId.Trim(), state, ct);
        return state;
    }

    /// <summary>A new password: a fresh 16-byte salt, PBKDF2-HMAC-SHA256, <see cref="DefaultIterations"/>.</summary>
    public static void SetPin(HubUser user, string pin)
    {
        user.PasswordSalt = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        user.HashIterations = DefaultIterations;
        user.HashAlgorithm = Sha256;
        user.PasswordHash = Hash(pin, user.PasswordSalt, user.HashIterations);
    }

    /// <summary>OWASP's figure for PBKDF2-HMAC-SHA256 (was 120,000 with SHA-1).</summary>
    public const int DefaultIterations = 600_000;

    /// <summary>HSMobileOpsPassword::policyFailure: digits only, 3 to 128. Blank when fine.</summary>
    /// <summary>The password rule (user, 6 Dec 2026, replacing digit PINs): 8 to 128 characters, at least one letter and one digit.</summary>
    public const string PasswordRule = "at least 8 characters, with at least one letter and one digit";
    public static string PasswordProblem(string pw) =>
        pw.Length < 8 || !pw.Any(char.IsLetter) || !pw.Any(char.IsDigit) ? $"The password must be {PasswordRule}."
        : pw.Length > 128 ? "The password must be at most 128 characters."
        : "";

    public Task<IReadOnlyList<HubUser>> ListAsync(string company, CancellationToken ct) => store.ListAsync(company.ToUpperInvariant(), ct);

    /// <summary>Every company that has users (the daily clean-up runs for each).</summary>
    public async Task<IReadOnlyList<string>> CompaniesAsync(CancellationToken ct)
    {
        if (_companies is { } c && _clock() - c.At < CurrentFor) return c.Rows;
        var rows = (await store.ListAsync("*", ct)).Select(u => u.Company.ToUpperInvariant()).Distinct().ToList();
        _companies = (_clock(), rows);
        return rows;
    }
    public Task<SignInState> StateAsync(string userId, CancellationToken ct) => store.GetStateAsync(userId.Trim(), ct);
    public Task<IReadOnlyDictionary<string, SignInState>> AllStatesAsync(CancellationToken ct) => store.AllStatesAsync(ct);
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
        Task.FromResult<IReadOnlyList<HubUser>>(_users.Values.Where(u => company == "*" || u.Company == company).ToList());

    public Task<SignInState> GetStateAsync(string userId, CancellationToken ct) => Task.FromResult(_state.GetValueOrDefault(userId) ?? new SignInState());
    public Task<IReadOnlyDictionary<string, SignInState>> AllStatesAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, SignInState>>(_state.ToDictionary(k => k.Key.ToUpperInvariant(), k => k.Value, StringComparer.OrdinalIgnoreCase));
    public Task SaveStateAsync(string userId, SignInState state, CancellationToken ct) { _state[userId] = state; return Task.CompletedTask; }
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
        // "*": every company.
        await foreach (var e in _users.QueryAsync<TableEntity>(company == "*" ? null : TableClient.CreateQueryFilter($"PartitionKey eq {company}"), cancellationToken: ct))
            list.Add(JsonSerializer.Deserialize<HubUser>(e.GetString("Json"), Json)!);
        return list;
    }

    public async Task<SignInState> GetStateAsync(string userId, CancellationToken ct)
    {
        var r = await _state.GetEntityIfExistsAsync<TableEntity>("S", userId.ToUpperInvariant(), cancellationToken: ct);
        return r.HasValue ? JsonSerializer.Deserialize<SignInState>(r.Value!.GetString("Json"), Json)! : new SignInState();
    }

    public async Task<IReadOnlyDictionary<string, SignInState>> AllStatesAsync(CancellationToken ct)
    {
        var all = new Dictionary<string, SignInState>(StringComparer.OrdinalIgnoreCase);
        await foreach (var e in _state.QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"PartitionKey eq {"S"}"), cancellationToken: ct))
            all[e.RowKey] = JsonSerializer.Deserialize<SignInState>(e.GetString("Json"), Json)!;
        return all;
    }

    public async Task SaveStateAsync(string userId, SignInState state, CancellationToken ct) =>
        await _state.UpsertEntityAsync(new TableEntity("S", userId.ToUpperInvariant()) { ["Json"] = JsonSerializer.Serialize(state, Json) }, TableUpdateMode.Replace, ct);
}
