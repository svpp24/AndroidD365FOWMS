// The count control portal's API: /api/portal-api/* (contract: docs/portal-api.md).
//
// Sign-in with the Hub user ID and PIN (UserDirectory); the session is a cookie signed like the
// device sessions but with its own key, so neither can stand in for the other. Every call works
// in one company (?company=) and checks, on every request, that the user still has that company
// and the count's store - access taken away in D365FO stops working within one user push.
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HsMobileOps.TokenFunction.Counting;
using HsMobileOps.TokenFunction.Users;

namespace HsMobileOps.TokenFunction.Portal;

/// <param name="PublicBase">This middleware's own address (https://host), for the setup QR code.</param>
public sealed record PortalRequest(string Method, string Path, IReadOnlyDictionary<string, string> Query, string? Cookie, string Body, string ContentType,
    string PublicBase = "", string? Idle = null);

public sealed record PortalAnswer(int Status, IReadOnlyDictionary<string, string> Headers, byte[] Body);

public sealed class PortalApi(UserDirectory users, CountService counts, ICountStore store, SessionTokens sessions, Func<string> defaultResource,
    Func<DateTimeOffset>? clock = null, HubAdmin? hub = null, Sku.SkuBuilder? sku = null, Cleanup.CleanupService? cleanup = null,
    Push.PushService? push = null, IItemCatalog? catalog = null, Sku.SkuInquiry? inquiry = null, HazardApi? hazard = null, Hub.IBlobs? rowFiles = null,
    Documents? documents = null, SavedCounts? saved = null, CauseFinder? causes = null, CountTotals? totals = null, Suggestions? suggestions = null,
    CountReasons? reasons = null)
{
    public const string CookieName = "hsmo_portal";
    /// <summary>A portal session ends after this long without use, and this long after signing in (user, 6 Dec 2026).</summary>
    public static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(30), SessionLimit = TimeSpan.FromHours(12);
    /// <summary>How long opening a review waits for D365FO's on-hand and cost (3 Dec 2026: a review stayed on Loading while D365FO did not answer).</summary>
    public static readonly TimeSpan OnHandWait = TimeSpan.FromSeconds(10);
    /// <summary>After D365FO did not answer, reviews open without asking it for this long (the page refreshes every 20 s).</summary>
    public static readonly TimeSpan OnHandRest = TimeSpan.FromMinutes(2);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> OnHandResting = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The review's on-hand read, given up after <see cref="OnHandWait"/>: the review opens without it and asks again later.</summary>
    private async Task<int> OnHandForReviewAsync(string company, string countId, CancellationToken ct, CountView? read = null)
    {
        if (OnHandResting.TryGetValue(company, out var until) && DateTimeOffset.UtcNow < until) return 0;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(OnHandWait);
        try { return await counts.OnHandForReviewAsync(company, countId, wait.Token, read); }
        catch (Exception e) when (e is OperationCanceledException or HttpRequestException && !ct.IsCancellationRequested)
        {
            OnHandResting[company] = DateTimeOffset.UtcNow + OnHandRest;
            return 0;
        }
    }

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);

    private sealed record Ctx(PortalUser User, string Company, PortalCompany Access, Actor Actor);

    public async Task<PortalAnswer> HandleAsync(PortalRequest req, CancellationToken ct)
    {
        try
        {
            return await Route(req, ct);
        }
        catch (JsonException)
        {
            return Fail(400, "INVALID_REQUEST", "The request body is not valid JSON.");
        }
        catch (ArgumentException e)
        {
            return Fail(400, "INVALID_REQUEST", e.Message);
        }
    }

    private async Task<PortalAnswer> Route(PortalRequest req, CancellationToken ct)
    {
        RowSource.Value = new(null);
        var p = req.Path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var m = req.Method.ToUpperInvariant();
        string At(int i) => i < p.Length ? Uri.UnescapeDataString(p[i]) : "";

        if (m == "POST" && At(0) == "signin" && p.Length == 1) return await SignIn(req, ct);
        if (m == "POST" && At(0) == "signin" && At(1) == "mfa" && p.Length == 2) return await SignInCode(req, ct);
        if (m == "POST" && At(0) == "signout" && p.Length == 1)
            return new PortalAnswer(200, new Dictionary<string, string> { ["Content-Type"] = "application/json", ["Set-Cookie"] = Cookie("", TimeSpan.Zero) }, Ok(new { success = true }).Body);
        if (m == "GET" && At(0) == "bins-template")
            return new PortalAnswer(200, new Dictionary<string, string> { ["Content-Type"] = "text/csv; charset=utf-8", ["Content-Disposition"] = "attachment; filename=bins-template.csv" },
                Encoding.UTF8.GetBytes(CountRules.TemplateCsv));

        // Everything else needs a signed-in user.
        if (SignedIn(req.Cookie) is not var (userId, started)) return Fail(401, "NOT_SIGNED_IN", "Sign in again.");
        // Signed out after 30 minutes without use (user, 6 Dec 2026): the browser says how long since the last click, key or
        // scroll in any portal tab, so the page's own refreshes do not keep a session open. Old pages send nothing: in use.
        var now = _clock();
        var idle = int.TryParse(req.Idle, out var idleSeconds) && idleSeconds > 0 ? TimeSpan.FromSeconds(idleSeconds) : TimeSpan.Zero;
        if (idle >= IdleLimit) return Fail(401, "SIGNED_OUT_IDLE", "You were signed out after 30 minutes without use. Sign in again.", clearCookie: true);
        // Server-Timing (user, 5 Dec 2026): the browser's network panel shows the user check and the page's own work apart.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var user = await users.CurrentAsync(userId, ct);
        var userMs = watch.Elapsed.TotalMilliseconds;
        if (user is null) return Fail(401, "NOT_SIGNED_IN", "You no longer have portal access. Sign in again.", clearCookie: true);
        var renewed = SessionCookie(user.UserId, started, now - idle);

        PortalAnswer answer;
        if (m == "GET" && At(0) == "me" && p.Length == 1) answer = Ok(new { success = true, user = UserJson(user) });
        else if (At(0) == "me") answer = await MyMfa(user.UserId, m, p.Skip(1).Select(Uri.UnescapeDataString).ToArray(), req, ct);
        else
        {
            var company = (req.Query.GetValueOrDefault("company") ?? "").Trim().ToUpperInvariant();
            if (!user.Companies.TryGetValue(company, out var access))
                return Fail(403, "NO_ACCESS", company.Length == 0 ? "Choose a legal entity." : $"You have no portal access in {company}.");
            var ctx = new Ctx(user, company, access, new Actor(user.UserId, "Portal"));
            answer = await Company(ctx, m, p.Select(Uri.UnescapeDataString).ToArray(), req, ct);
        }
        var headers = new Dictionary<string, string>(answer.Headers)
        {
            ["Set-Cookie"] = renewed,
            ["Server-Timing"] = FormattableString.Invariant($"user;dur={userMs:0.0}, work;dur={watch.Elapsed.TotalMilliseconds - userMs:0.0}")
                + (RowSource.Value?.Value is { } from ? $", rows;desc={from}" : ""),
        };
        return answer with { Headers = headers };
    }

    /// <summary>
    /// The menu's badge numbers in one call (user, 5 Dec 2026), counted as the portal did from five lists:
    /// new feedback for everyone; failed postings, active devices, open setup codes and active users for admins.
    /// </summary>
    public static readonly TimeSpan BadgeWait = TimeSpan.FromSeconds(3);
    /// <summary>The longest a portal page waits for D365FO before it says D365FO is not answering.</summary>
    public static readonly TimeSpan D365Wait = TimeSpan.FromSeconds(8);

    private async Task<Dictionary<string, int?>> BadgesAsync(Ctx c, PortalRequest req, CancellationToken ct)
    {
        async Task<int?> Count(string[] path, Func<JsonNode, bool> keep)
        {
            // Failed postings come from D365FO: a badge it does not answer for in time is left out (asked again on the next refresh).
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(BadgeWait);
            try
            {
                var call = Company(c, "GET", path, req with { Body = "" }, wait.Token);
                if (await Task.WhenAny(call, Task.Delay(BadgeWait, ct)) != call) { _ = call.ContinueWith(t => _ = t.Exception, TaskScheduler.Default); return null; }
                var a = await call;
                return a.Status == 200 && JsonNode.Parse(a.Body) is JsonArray rows ? rows.Count(r => r is not null && keep(r)) : null;
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { return null; }
        }
        var admin = c.Access.Admin;
        var feedback = hub is null ? Task.FromResult<int?>(null) : hub.NewFeedbackCountAsync(Caller(c, req), ct);
        var failed = admin ? Count(["admin", "failed-postings"], _ => true) : Task.FromResult<int?>(null);
        var hubBadges = admin && hub is not null ? hub.AdminBadgesAsync(c.Company, ct) : null;
        (int, int, int)? counted = null;
        try { if (hubBadges is not null) counted = await hubBadges; } catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { }
        await Task.WhenAll(feedback, failed);
        return new() { ["feedback"] = feedback.Result, ["failed"] = failed.Result, ["devices"] = counted?.Item1, ["codes"] = counted?.Item2, ["users"] = counted?.Item3 };
    }

    private async Task<PortalAnswer> Company(Ctx c, string m, string[] p, PortalRequest req, CancellationToken ct)
    {
        string At(int i) => i < p.Length ? p[i] : "";
        JsonObject Body() => string.IsNullOrWhiteSpace(req.Body) ? [] : JsonNode.Parse(req.Body) as JsonObject ?? throw new JsonException();

        // The counting pages are for portal admins and count supervisors (user, 2 Dec 2026); others see Feedback only.
        if (At(0) is "stores" or "locations" or "counters" or "log" or "counts" or "saved-counts" or "item-categories" or "items" or "overview" or "suggestions" && !c.Access.Counting)
            return Fail(403, "NO_ACCESS", "Counting is for count supervisors. Ask your administrator to make you one in Users.");
        switch (At(0))
        {
            case "stores" when m == "GET":
                return Ok(await Stores(c, ct));
            case "counters" when m == "GET":
            {
                var shop = (req.Query.GetValueOrDefault("store") ?? "").Trim();
                if (!MayUse(c, shop)) return Fail(403, "NO_ACCESS", $"You can't see {shop}.");
                return Ok((await CountersAsync(c.Company, shop, ct)).Select(u => new { userId = u.UserId, name = u.Name }).ToList());
            }
            case "locations" when m == "GET" && hub is not null:
                return await hub.LocationsAsync(Caller(c, req), req.Query.GetValueOrDefault("store") ?? "", ct);
            case "log" when m == "GET":
            {
                // A page of the company's log, newest first (user, 5 Dec 2026). From the company log index a page at a time
                // (performance test 6 Dec 2026: reading every line for each page took over 90 s at 2 million lines).
                // ?after: where the page starts (the last page's next); ?q: search; ?store; ?size.
                var shop = (req.Query.GetValueOrDefault("store") ?? "").Trim();
                var find = (req.Query.GetValueOrDefault("q") ?? "").Trim();
                var after = (req.Query.GetValueOrDefault("after") ?? "").Trim();
                var size = JournalLines.ClampSize(int.TryParse(req.Query.GetValueOrDefault("size"), out var z) ? z : null, await counts.PageSizeAsync(c.Company, ct));
                bool Keep(string countId, LogEntry e) => MayUse(c, CountService.StoreOf(countId))
                    && (find.Length == 0 || $"{countId} {e.Who} {e.Where} {e.What}".Contains(find, StringComparison.OrdinalIgnoreCase));
                if (!after.StartsWith("o:", StringComparison.Ordinal))
                {
                    var pg = await store.CompanyLogPageAsync(c.Company, shop.Length == 0 ? null : shop, after, size, Keep, TimeSpan.FromSeconds(8), ct);
                    if (pg.Ready)
                        return Ok(new
                        {
                            rows = pg.Rows.Select(r => new { countId = r.CountId, at = r.Entry.At, who = r.Entry.Who, where = r.Entry.Where, what = r.Entry.What }).ToList(),
                            next = pg.Next, size,
                            // A search that ran out of time before filling the page: how far back it looked.
                            searchedTo = find.Length > 0 && pg.Next.Length > 0 && pg.Rows.Count < size ? pg.ScannedTo : null,
                        });
                }
                // Until the index has the older lines: every line, a page of it ("o:" + where the page starts).
                var allowed = (await store.ListCountsAsync(c.Company, null, ct)).Where(h => MayUse(c, h.Store))
                    .Select(h => h.CountId).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var rows = (await store.GetCompanyLogAsync(c.Company, ct))
                    .Where(r => allowed.Contains(r.CountId) && (shop.Length == 0 || r.CountId.StartsWith(shop + "-C-", StringComparison.OrdinalIgnoreCase)) && Keep(r.CountId, r.Entry))
                    .OrderByDescending(r => r.Entry.At).ToList();
                var from = after.StartsWith("o:", StringComparison.Ordinal) && int.TryParse(after[2..], out var o) ? Math.Max(0, o) : 0;
                return Ok(new
                {
                    rows = rows.Skip(from).Take(size).Select(r => new { countId = r.CountId, at = r.Entry.At, who = r.Entry.Who, where = r.Entry.Where, what = r.Entry.What }).ToList(),
                    next = from + size < rows.Count ? $"o:{from + size}" : "", size, searchedTo = (DateTimeOffset?)null,
                });
            }
            case "admin":
                return await Admin(c, m, p, req, ct);
            case "badges" when m == "GET":
                return Ok(await BadgesAsync(c, req, ct));
            case "feedback" when hub is not null:
                return await hub.FeedbackAsync(Caller(c, req), m, p, req.Body, req.Query, ct) ?? Fail(404, "NOT_FOUND", "No such call.");
            case "item-categories" when m == "GET":
            case "items" when m == "GET" || m == "POST":
                return await ItemsAsync(c, m, p, req, ct);
            case "counts":
                break;
            // Suggested counts (counting plan phase 5): the lists of the stores the user may see; Remove; Start count (never released).
            case "suggestions" when suggestions is not null:
            {
                var mayAll = c.Access.Admin || c.Access.Stores.Contains("*");
                if (m == "GET" && At(1) == "")
                {
                    var setup = await suggestions.SetupAsync(c.Company, ct);
                    var list = await suggestions.ListAsync(c.Company, mayAll ? null : c.Access.Stores.ToList(), ct);
                    var runs = (await suggestions.RunsAsync(c.Company, ct)).Where(r => MayUse(c, r.Store)).ToList();
                    return Ok(new { itemsPerDay = setup.ItemsPerDay, stores = setup.Stores.Where(s => MayUse(c, s)).ToList(), runs, items = list });
                }
                var b = Body();
                var shop = (b["store"]?.ToString() ?? "").Trim().ToUpperInvariant();
                if (!MayUse(c, shop)) return Fail(403, "NO_ACCESS", $"You can't see {shop}.");
                if (m == "POST" && At(1) == "remove")
                    return await suggestions.RemoveAsync(c.Company, shop, b["itemId"]?.ToString() ?? "", b["removed"]?.GetValue<bool>() != false, ct)
                        ? Ok(new { ok = true }) : Fail(404, "NOT_FOUND", "That item is not on the list any more.");
                if (m == "POST" && At(1) == "start") return Result(await suggestions.StartAsync(c.Company, shop, c.Actor, ct));
                return Fail(404, "NOT_FOUND", "No such call.");
            }
            // The Overview's graphs (counting plan phase 3): from the daily totals; ?store, ?weeks 4, 8 or 12.
            case "overview" when m == "GET" && totals is not null:
            {
                var shop = (req.Query.GetValueOrDefault("store") ?? "").Trim();
                if (shop.Length > 0 && !MayUse(c, shop)) return Fail(403, "NO_ACCESS", $"You can't see {shop}.");
                var mayAll = c.Access.Admin || c.Access.Stores.Contains("*");
                var weeks = int.TryParse(req.Query.GetValueOrDefault("weeks"), out var wk) ? wk : 4;
                if (At(1) == "differences")
                {
                    // A cause's bar opened: its differences in those weeks, the largest value first.
                    var cause = req.Query.GetValueOrDefault("cause") ?? "";
                    var from = DateTime.Parse(CountTotals.WeekOf(DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyy-MM-dd")), System.Globalization.CultureInfo.InvariantCulture)
                        .AddDays(-7 * ((weeks is 4 or 8 or 12 ? weeks : 4) - 1)).ToString("yyyy-MM-dd");
                    var list = (await totals.Results.ListAsync(c.Company, from, shop.Length > 0 ? shop : null, ct))
                        .Where(r => MayUse(c, r.Store) && r.Method != ResultMethods.OldMethod && r.Difference is { } d && d != 0
                            && (r.Cause.Length == 0 ? Causes.NoCause : r.Cause) == cause)
                        .OrderByDescending(r => Math.Abs(r.Difference!.Value) * (r.UnitCost ?? 0)).Take(500)
                        .Select(r => new { store = r.Store, countId = r.CountId, day = r.Day, itemId = r.ItemId, category = r.Category, location = r.Location,
                            counted = r.Quantity, onHand = r.OnHand, difference = r.Difference, value = r.Difference * (r.UnitCost ?? 0), strength = r.CauseStrength }).ToList();
                    return Ok(list);
                }
                return Ok(await totals.OverviewAsync(c.Company, mayAll ? null : c.Access.Stores.ToList(), shop, weeks, ct));
            }
            // Saved counts (user, 18 Dec 2026): Counting/SavedCounts.cs.
            case "saved-counts" when saved is not null:
                return await SavedCountsAsync(saved, c, m, At(1), At(2), Body(), ct);
            // Purchase orders, transfer orders, inventory adjustments and BOM journals (user, 14 Dec 2026): Portal/Documents.cs.
            case "documents" when documents is not null:
                return await DocumentsAsync(c, m, p, req, ct);
            default:
                return Fail(404, "NOT_FOUND", "No such call.");
        }

        if (p.Length == 1)
        {
            if (m == "GET") return Ok((await Visible(c, req.Query.GetValueOrDefault("store"), ct)).Select(Summary).ToList());
            if (m != "POST") return Fail(404, "NOT_FOUND", "No such call.");
            var b = Body();
            var storeId = (b["store"]?.ToString() ?? "").Trim().ToUpperInvariant();
            if (!MayUse(c, storeId)) return Fail(403, "NO_ACCESS", $"You can't make counts in {storeId}.");
            DateTimeOffset? due = DateTimeOffset.TryParse(b["due"]?.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;
            var type = b["type"]?.ToString() ?? "";
            IReadOnlyList<string>? cycleItems = null;
            var categories = Strings(b["categories"]);
            if (type == CountTypes.Cycle)
            {
                // The items are worked out here, from the store's items now: picked ones it has, and every item of the categories.
                var all = catalog is null ? null : await catalog.ItemsAsync(defaultResource(), c.Company, storeId, ct);
                if (all is null) return Fail(409, "NO_ITEM_COPY", "The middleware has no copy of the items yet. Read them on the Data sync page first.");
                cycleItems = ItemPicks.Resolve(all, Strings(b["items"]), categories);
            }
            var bins = Bins(b);
            var countLocation = (b["location"]?.ToString() ?? "").Trim();
            // The bin step skipped (user, 15 Dec 2026): counted by location, or the store as a whole when it has none.
            var noBins = b["noBins"]?.GetValue<bool>() == true;
            if (noBins)
            {
                var places = hub is null ? null : await hub.ReadLocationsAsync(c.Company, storeId, ct);
                if (places is null && countLocation.Length == 0)
                    return Fail(409, "LOCATIONS_NOT_READ", $"The locations of {storeId} could not be read, so a count without bins can't be made now. Try again, or add bins.");
                // Who counts which location: the form's rows carry the location only ("" for the store as a whole).
                var asked = bins.Where(x => x.AssignedTo.Length > 0).GroupBy(x => x.Location.Trim(), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First().AssignedTo, StringComparer.OrdinalIgnoreCase);
                bins = CountRules.LocationUnits(places ?? [], countLocation, storeId).Select(x => x with { AssignedTo = asked.GetValueOrDefault(x.Location, "") }).ToList();
            }
            // Every location gets bins (user, 7 Dec 2026): each bin is in one of the store's locations, and each
            // location of the count (one, or the store's every one) has a bin. Not checked when the middleware has
            // no copy of the store's locations.
            if (hub is not null && !(noBins && bins.All(x => x.Location.Length == 0)) && CountRules.LocationProblem(bins, await hub.StoreLocationsAsync(c.Company, storeId, ct), countLocation) is { } where)
                return Fail(400, "BIN_LOCATIONS", where);
            if (await NotACounter(c.Company, storeId, bins.Select(x => x.AssignedTo), ct) is { } unknown) return unknown;
            return Result(await counts.CreateAsync(defaultResource(), c.Company, storeId, type, countLocation,
                b["description"]?.ToString() ?? "", due, bins, b["release"]?.GetValue<bool>() == true, c.Actor, ct,
                cycleItems: cycleItems, categories: categories, noBins: noBins));
        }

        var countId = At(1).ToUpperInvariant();
        var view = await counts.ViewAsync(c.Company, countId, ct);
        if (view is null || !MayUse(c, view.Header.Store)) return Fail(404, "NO_COUNT", $"Count {countId} was not found.");
        var op = At(2);

        if (m == "GET")
        {
            // Under review: D365FO on-hand and cost for the lines not read yet, the whole count in
            // one call; nothing is asked once they are read (user, 1 Dec 2026: fewer calls).
            var onHandRead = false;
            if (view.State is CountStates.Review or CountStates.Recounts or CountStates.Accepted
                && (op == "" && p.Length == 2 || op is "journal-lines" or "latest-lines" or "location-items" or "review-items" or "causes" || op == "bins" && At(4) == "versions")
                && await OnHandForReviewAsync(c.Company, countId, ct, view) > 0)
            {
                await counts.RulesQuietlyAsync(c.Company, countId); // the count rules, now the on-hand is there
                view = (await counts.ViewAsync(c.Company, countId, ct))!;
                onHandRead = true;
            }
            switch (op)
            {
                case "" when p.Length == 2:
                {
                    // Posting (user, 2 Dec 2026): the Post button shows for users who can post and is enabled when
                    // D365FO's Inventory hub parameters allow posting this count type.
                    var (parameter, reached) = view.Header.JournalId.Length > 0 && view.Header.Posted is null
                        ? await counts.ParameterForAsync(view.Header, TimeSpan.FromSeconds(5), ct) : (null, true);
                    return Ok(new
                    {
                        count = Summary(view), bins = view.Bins.Select(BinJson).ToList(),
                        // What the count rules decided (parts B and C).
                        ruleDecisions = view.Header.RuleDecisions,
                        maxRecounts = await counts.MaxRecountsAsync(c.Company, ct),
                        // Lines per page (Settings › General): the bin page and Items by location start with it.
                        pageSize = await counts.PageSizeAsync(c.Company, ct),
                        posting = new
                        {
                            canPost = c.Access.CanPost, allowed = parameter?.AllowPosting, journalNameId = parameter?.JournalNameId ?? "",
                            typeText = CountService.TypeText(view.Header.Type),
                            // False when D365FO did not answer in 5 s (user, 4 Dec 2026: "if D365FO is not reachable give the message").
                            reachable = reached,
                        },
                    });
                }
                case "items":
                {
                    // A cycle count's items, with name and category when the item copy has them.
                    var ids = view.Header.Type == CountTypes.Cycle ? await store.GetItemsAsync(c.Company, countId, ct) : [];
                    var known = catalog is null || ids.Count == 0 ? null : await catalog.ItemsAsync(view.Header.Resource, c.Company, view.Header.Store, ct);
                    var byId = (known ?? []).GroupBy(i => i.ItemId, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
                    return Ok(ids.Select(i => new { itemId = i, name = byId.GetValueOrDefault(i)?.Name ?? "", category = byId.GetValueOrDefault(i)?.Category ?? "" }).ToList());
                }
                case "latest-lines":
                {
                    // Every live bin's latest round in one call (Items by location): a 1000-bin count was 1000 calls from the browser.
                    var want = view.Bins.Where(b => !b.IsDeleted && b.Latest is { Empty: false }).Select(b => (b.BinId, b.Latest!.Number)).ToList();
                    var got = new System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyList<CountLine>>();
                    await CountService.Each(want, async (k, t) => got[k.BinId] = await store.GetLinesAsync(c.Company, countId, k.BinId, k.Number, t), ct);
                    return Ok(want.ToDictionary(k => k.BinId, k => got[k.BinId]));
                }
                case "location-items":
                {
                    // Items by location one page at a time (user, 4 Dec 2026): ?page, size, filter (all/over/short/multi), q,
                    // loc (one location's items; "~" = no location), sort, dir. ?all=1: every row that passes, for Excel.
                    var defaultSize = await counts.PageSizeAsync(c.Company, ct);
                    var all = req.Query.GetValueOrDefault("all") == "1";
                    var page = all ? 1 : int.TryParse(req.Query.GetValueOrDefault("page"), out var pg) ? pg : 1;
                    var asked = int.TryParse(req.Query.GetValueOrDefault("size"), out var sz) ? sz : (int?)null;
                    // The page the screen opens on (user, 6 Dec 2026: "make the first open faster with the summary page").
                    var opening = !all && page == 1 && req.Query.GetValueOrDefault("filter") is null or "" or "all" && string.IsNullOrWhiteSpace(req.Query.GetValueOrDefault("q"))
                        && string.IsNullOrEmpty(req.Query.GetValueOrDefault("loc")) && req.Query.GetValueOrDefault("sort") is null or "" or "loc" && req.Query.GetValueOrDefault("dir") != "-1";
                    var openSize = JournalLines.ClampSize(asked, defaultSize);
                    if (opening && !onHandRead && FirstPageShortcut(LocCache, $"{c.Company}|{countId}", LocationSig(view)) is { } locSig
                        && await FirstPageAsync(LocationFirstFile, $"{c.Company}|{countId}", locSig, openSize, defaultSize, ct) is { } ready)
                    {
                        // The rows, and their sorted order and summaries, behind the answer: page 2 then only pages (user, 6 Dec 2026: "make page 2 faster too").
                        WarmUp(async () => { _ = LocationItems.Page(await LocationRowsAsync(c.Company, countId, view, false, CancellationToken.None),
                            LocationItems.LiveBins(view.Bins), null, null, null, null, 1, 1, openSize, defaultSize); });
                        return Answer(ready);
                    }
                    var rows = await LocationRowsAsync(c.Company, countId, view, onHandRead, ct);
                    var live = LocationItems.LiveBins(view.Bins);
                    var size = all ? Math.Max(1, rows.Count) : openSize;
                    var answer = LocationItems.Page(rows, live, req.Query.GetValueOrDefault("filter"), req.Query.GetValueOrDefault("q"),
                        req.Query.GetValueOrDefault("loc") is { Length: > 0 } loc ? (loc == "~" ? "" : loc) : null, req.Query.GetValueOrDefault("sort"),
                        req.Query.GetValueOrDefault("dir") == "-1" ? -1 : 1, page, size, defaultSize);
                    if (opening) StoreFirstPage(LocationFirstFile, $"{c.Company}|{countId}", LocationSig(view), openSize, defaultSize, rows.Count, answer);
                    // ?lean=1: without the location totals, which the screen has from page 1 (user, 6 Dec 2026: "make items by
                    // location page 2 faster too" - a 500,000-line count's 2,500 locations were 90 KB of every page).
                    if (req.Query.GetValueOrDefault("lean") == "1" && !opening) answer = answer with { Locations = null };
                    return Ok(answer);
                }
                case "review-items":
                {
                    // The review's items (user, 15 Dec 2026: "display all the items counted, if expanded drill down of location,
                    // bins"): every item counted, all its locations together, a page at a time. ?item (a row's key): its locations
                    // and bins. The numbers are Items by location's.
                    var defaultSize = await counts.PageSizeAsync(c.Company, ct);
                    var rows = await LocationRowsAsync(c.Company, countId, view, onHandRead, ct);
                    if (req.Query.GetValueOrDefault("item") is { Length: > 0 } item) return Ok(ReviewItems.Places(rows, item));
                    return Ok(ReviewItems.Page(rows, req.Query.GetValueOrDefault("filter"), req.Query.GetValueOrDefault("q"), req.Query.GetValueOrDefault("sort"),
                        req.Query.GetValueOrDefault("dir") == "-1" ? -1 : 1, int.TryParse(req.Query.GetValueOrDefault("page"), out var pg) ? pg : 1,
                        req.Query.GetValueOrDefault("all") == "1" ? int.MaxValue : JournalLines.ClampSize(int.TryParse(req.Query.GetValueOrDefault("size"), out var sz) ? sz : null, defaultSize)));
                }
                case "reasons" when reasons is not null:
                {
                    // Reasons for the differences (part C4): the list to choose from, those given, and the items the count rules accepted.
                    var setup = await reasons.SetupAsync(c.Company, ct);
                    if (setup.Reasons.Count == 0) return Ok(new { reasons = setup.Reasons, required = false });
                    return Ok(new
                    {
                        reasons = setup.Reasons, required = setup.Required, items = await reasons.OfAsync(c.Company, countId, ct),
                        within = CountReasons.Within(view.Header, await LocationRowsAsync(c.Company, countId, view, false, ct)),
                        open = view.Header is { Cancelled: false, Posted: null, JournalRequested: false, JournalId.Length: 0 },
                    });
                }
                case "causes" when causes is not null:
                {
                    // Likely causes of the review's differences (counting plan phase 2): asked after the items, so they never
                    // hold the review up. Per location row, and per item the first Strong one of its rows.
                    var rows = await LocationRowsAsync(c.Company, countId, view, onHandRead, ct);
                    var found = await causes.FindAsync(view.Header, ReviewItems.CauseLines(rows), ct);
                    var items = new Dictionary<string, Cause>();
                    foreach (var r in rows)
                        if (found.TryGetValue(r.Key, out var cause))
                        {
                            var k = ReviewItems.ItemKey(r);
                            if (!items.TryGetValue(k, out var had) || had.Name == Causes.NoCause || had.Strength != Causes.Strong && cause.Strength == Causes.Strong) items[k] = cause;
                        }
                    return Ok(new { places = found, items });
                }
                case "item-names":
                {
                    // Names of the items counted in any bin (bin page, Items by location; user, 3 Dec 2026). Empty when the item copy has none.
                    var ids = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
                    // ?bin: that bin's items only (performance test 6 Dec 2026: the bin page read all 500,000 lines of a big count for its names).
                    var oneBin = req.Query.GetValueOrDefault("bin") is { Length: > 0 } wanted ? wanted.ToUpperInvariant() : null;
                    await CountService.Each(view.Bins.Where(b => oneBin is null || b.BinId == oneBin).SelectMany(b => b.Versions.Where(v => !v.Empty).Select(v => (b.BinId, v.Number))), async (k, t) =>
                    {
                        foreach (var l in await store.GetLinesAsync(c.Company, countId, k.BinId, k.Number, t)) ids.TryAdd(l.ItemId, 0);
                    }, ct);
                    if (catalog is null || ids.Count == 0) return Ok(new Dictionary<string, string>());
                    var known = await catalog.ItemsAsync(view.Header.Resource, c.Company, view.Header.Store, ct);
                    return Ok((known ?? []).Where(i => ids.ContainsKey(i.ItemId)).GroupBy(i => i.ItemId, StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(g => g.Key, g => g.First().Name ?? ""));
                }
                case "log":
                {
                    // ?page: one page, newest first (performance test 6 Dec 2026: a big count's 20,000 lines were 2.5 MB each
                    // refresh); ?q search; ?bin: the lines that name the bin. Without page: every line, as before.
                    var all = (await store.GetLogAsync(c.Company, countId, ct)).OrderByDescending(e => e.At).AsEnumerable();
                    if (req.Query.GetValueOrDefault("bin") is { Length: > 0 } bin)
                    {
                        var named = new System.Text.RegularExpressions.Regex($"(^|[^A-Z0-9._-]){System.Text.RegularExpressions.Regex.Escape(bin)}([^A-Z0-9._-]|$)");
                        all = all.Where(e => named.IsMatch(e.What ?? ""));
                    }
                    if (req.Query.GetValueOrDefault("q") is { Length: > 0 } find)
                        all = all.Where(e => $"{e.Who} {e.Where} {e.What}".Contains(find.Trim(), StringComparison.OrdinalIgnoreCase));
                    var lines = all.Select(e => new { at = e.At, who = e.Who, where = e.Where, what = CountRules.Words(view.Header, view.Bins, e.What ?? "") });
                    if (req.Query.GetValueOrDefault("page") is not { } pageText) return Ok(lines.ToList());
                    var list = lines.ToList();
                    var size = JournalLines.ClampSize(int.TryParse(req.Query.GetValueOrDefault("size"), out var sz) ? sz : null, await counts.PageSizeAsync(c.Company, ct));
                    var pages = Math.Max(1, (list.Count + size - 1) / size);
                    var page = Math.Clamp(int.TryParse(pageText, out var pg) ? pg : 1, 1, pages);
                    return Ok(new { rows = list.Skip((page - 1) * size).Take(size).ToList(), total = list.Count, page, size, pages });
                }
                case "overlaps":
                    return Ok((await counts.OverlapsAsync(c.Company, countId, ct)).Overlaps);
                case "journal-lines":
                {
                    // What the journal holds (or will hold): this count's accepted totals per stock key,
                    // with D365FO on-hand as read when the counts arrived. Other counts are not compared.
                    // Paged (user, 4 Dec 2026: large counts took long to load): ?page= answers one page, the filters and the
                    // summary over every line. Without page: every line, as before.
                    if (req.Query.GetValueOrDefault("page") is not { } pageText) return Ok(await JournalRowsAsync(c.Company, countId, view, onHandRead, ct));
                    var defaultSize = await counts.PageSizeAsync(c.Company, ct);
                    var size = JournalLines.ClampSize(int.TryParse(req.Query.GetValueOrDefault("size"), out var sz) ? sz : null, defaultSize);
                    var page = int.TryParse(pageText, out var pg) ? pg : 1;
                    var variance = req.Query.GetValueOrDefault("variance") == "1";
                    // The page the screen opens on, with the summary (user, 6 Dec 2026: "make the first open faster with the summary page").
                    var nf = req.Query.GetValueOrDefault("nf");
                    var opening = page == 1 && !variance && string.IsNullOrWhiteSpace(req.Query.GetValueOrDefault("q")) && string.IsNullOrEmpty(nf);
                    if (opening && !onHandRead && FirstPageShortcut(RowCache, $"{c.Company}|{countId}", JournalSig(view)) is { } jSig
                        && await FirstPageAsync(JournalFirstFile, $"{c.Company}|{countId}", jSig, size, defaultSize, ct) is { } ready)
                    {
                        // The rows and their summary behind the answer (user, 6 Dec 2026: "make page 2 faster too").
                        WarmUp(async () => { _ = JournalLines.Page(await JournalRowsAsync(c.Company, countId, view, false, CancellationToken.None), 1, size, defaultSize, false, null); });
                        return Answer(ready);
                    }
                    var rows = await JournalRowsAsync(c.Company, countId, view, onHandRead, ct);
                    var answer = JournalLines.Page(rows, page, size, defaultSize, variance, req.Query.GetValueOrDefault("q"), nf);
                    if (opening) StoreFirstPage(JournalFirstFile, $"{c.Company}|{countId}", JournalSig(view), size, defaultSize, rows.Count, answer);
                    return Ok(answer);
                }
                case "bins" when At(4) == "versions" && int.TryParse(At(5), out var n):
                    return Ok(await store.GetLinesAsync(c.Company, countId, At(3).ToUpperInvariant(), n, ct));
            }
            return Fail(404, "NOT_FOUND", "No such call.");
        }
        if (m != "POST") return Fail(404, "NOT_FOUND", "No such call.");

        switch (op)
        {
            case "bins" when p.Length == 3:
            {
                var b = Body();
                return Result(await counts.AddBinsAsync(c.Company, countId, Bins(b), b["firstRow"]?.GetValue<int>() ?? 1, c.Actor, ct));
            }
            case "bins" when At(3) == "upload":
            {
                IReadOnlyList<BinInput> rows;
                try { rows = CountRules.ParseCsv(req.Body); }
                catch (ArgumentException e) { return Fail(400, "BAD_FILE", e.Message); }
                return Result(await counts.AddBinsAsync(c.Company, countId, rows, 2, c.Actor, ct));
            }
            case "bins" when At(4) == "delete":
                return Result(await counts.DeleteBinAsync(c.Company, countId, At(3), c.Actor, ct));
            case "bins" when At(4) == "empty":
                return Result(await counts.MarkEmptyAsync(c.Company, countId, At(3), c.Actor, ct));
            case "bins" when At(4) == "restore":
                return Result(await counts.RestoreBinAsync(c.Company, countId, At(3), c.Actor, ct));
            case "bins" when At(4) == "release":
                return Result(await counts.ReleaseBinAsync(c.Company, countId, At(3), Body()["keep"]?.GetValue<bool>() ?? false, c.Actor, ct));
            case "bins" when At(4) == "accept":
                return Result(await counts.AcceptAsync(c.Company, countId, At(3), Body()["version"]?.GetValue<int>() ?? 0, c.Actor, ct));
            case "assign":
            {
                var b = Body();
                var user = (b["userId"]?.ToString() ?? "").Trim().ToUpperInvariant();
                return await NotACounter(c.Company, view.Header.Store, [user], ct)
                    ?? Result(await counts.AssignAsync(c.Company, countId, Strings(b["bins"]), user, c.Actor, ct));
            }
            case "release":
                return Result(await counts.ReleaseAsync(c.Company, countId, c.Actor, ct));
            case "cancel":
                return Result(await counts.CancelAsync(c.Company, countId, c.Actor, ct));
            case "recount":
            {
                var bins = Body()["bins"] is JsonArray a ? a.Select(x => x!.ToString()).ToList() : null;
                return Result(await counts.RecountAsync(c.Company, countId, bins, c.Actor, ct));
            }
            // One item counted again in the bins picked (19 Dec 2026).
            case "recount-item" when m == "POST":
            {
                var b = Body();
                var bins = b["bins"] is JsonArray a ? a.Select(x => x!.ToString()).ToList() : [];
                return Result(await counts.RecountItemAsync(c.Company, countId, b["itemId"]?.ToString() ?? "", bins, c.Actor, ct));
            }
            case "reason" when reasons is not null:
            {
                var b = Body();
                return Result(await reasons.SetAsync(view.Header, b["key"]?.ToString() ?? "", b["reason"]?.ToString() ?? "", c.Actor, ct));
            }
            case "accept-all" or "journal" when reasons is not null
                && await reasons.MissingAsync(view.Header, () => LocationRowsAsync(c.Company, countId, view, false, ct), ct) is { } missing:
                return Result(missing, conflict: true);
            case "accept-all":
                return Result(await counts.AcceptAllAsync(c.Company, countId, c.Actor, ct));
            // A person takes back what the count rules decided about an item (until the journal is created).
            case "take-back" when m == "POST":
                return Result(await counts.TakeBackAsync(c.Company, countId, Body()["key"]?.ToString() ?? "", c.Actor, ct));
            case "overlaps":
            {
                var b = Body();
                return Result(await counts.DecideOverlapAsync(c.Company, countId, b["stockKey"]?.ToString() ?? "", (b["otherCountId"]?.ToString() ?? "").ToUpperInvariant(),
                    b["decision"]?.ToString() ?? "", c.Actor, ct));
            }
            case "journal":
                return Result(await counts.CreateJournalAsync(c.Company, countId, c.Actor, ct), conflict: true);
            case "post":
                // Only users given "Can post journals" (Users page); D365FO's parameters decide the rest (CountService.PostAsync).
                if (!c.Access.CanPost) return Fail(403, "NO_POST_RIGHT", "You can't post journals. Ask an admin for \"Can post journals\".");
                return Result(await counts.StartPostingAsync(c.Company, countId, c.Actor, ct), conflict: true);
            case "rewrite-journal":
                return Result(await counts.RewriteMissingAsync(c.Company, countId, c.Actor, ct), conflict: true);
            case "hold":
                return Result(await counts.HoldAsync(c.Company, countId, Body()["hold"]?.GetValue<bool>() == true, c.Actor, ct));
        }
        return Fail(404, "NOT_FOUND", "No such call.");
    }

    /// <summary>
    /// The Webhooks page: one webhook per calling app (its Entra client ID), the secret shown only
    /// when made, a test call, and the queued requests with Send again.
    /// </summary>
    private async Task<PortalAnswer> WebhooksAsync(Ctx c, string m, string a2, string a3, string body, CancellationToken ct)
    {
        var hooks = hazard!.Hooks!;
        static object View(HazardWebhook h) => new
        {
            clientId = h.ClientId, name = h.Name, url = h.Url, enabled = h.Enabled, secretSet = h.Secret.Length > 0,
            secretMade = h.SecretMade, updated = h.Updated, updatedBy = h.UpdatedBy,
        };
        switch (m, a2, a3)
        {
            case ("GET", "", ""):
            {
                var saved = await hooks.HooksAsync(ct);
                var allowed = hazard.Clients.Select(x => x.ToLowerInvariant()).ToHashSet();
                var apps = saved.Select(h => (object)new { hook = View(h), allowed = allowed.Contains(h.ClientId) })
                    .Concat(allowed.Where(id => saved.All(h => h.ClientId != id)).Order().Select(id => (object)new { hook = (object?)null, clientId = id, allowed = true }))
                    .ToList();
                var requests = (await hooks.RecentAsync(100, ct)).Select(r => new
                {
                    r.RequestId, r.Client, r.Company, r.Store, r.Reference, r.Lines, r.State, r.CountId, r.ErrorCode, r.Message,
                    r.Received, r.Done, r.Delivery, r.DeliveryTries, r.NextDelivery, r.Delivered, r.DeliveryError,
                }).ToList();
                return Ok(new { apps, requests, largeRequest = HazardHooks.LargeRequest });
            }
            case ("POST", "", ""):
            {
                var b = JsonNode.Parse(body.Length == 0 ? "{}" : body) as JsonObject ?? [];
                var clientId = b["clientId"]?.ToString().Trim() ?? "";
                var url = b["url"]?.ToString().Trim() ?? "";
                if (!Guid.TryParse(clientId, out _)) return Fail(400, "INVALID_REQUEST", "The app's client ID is a GUID, as in Entra.");
                if (HazardHooks.UrlProblem(url) is { } problem) return Fail(400, "INVALID_URL", problem);
                var (hook, secret) = await hooks.SaveHookAsync(clientId, b["name"]?.ToString() ?? "", url, b["enabled"]?.GetValue<bool>() ?? true, c.User.UserId, ct);
                return Ok(new { hook = View(hook), secret });
            }
            case ("POST", "requests", _) when a3.Length > 0:
            {
                var r = await hooks.ResendAsync(a3, ct);
                return r is null ? Fail(404, "NO_REQUEST", $"{a3} is not a finished request.") : Ok(new { });
            }
            case ("POST", _, "secret"):
            {
                var secret = await hooks.NewSecretAsync(a2, c.User.UserId, ct);
                return secret is null ? Fail(404, "NO_WEBHOOK", "No webhook for this app.") : Ok(new { secret });
            }
            case ("POST", _, "ping"):
            {
                var (status, error) = await hooks.PingAsync(a2, ct);
                return Ok(new { status, error, ok = status is >= 200 and < 300 });
            }
            case ("POST", _, "delete"):
                await hooks.DeleteHookAsync(a2, ct);
                return Ok(new { });
        }
        return Fail(404, "NOT_FOUND", "No such call.");
    }

    /// <summary>
    /// The hazard API's two pages (user, 17 Dec 2026): the requests that came in, and what a calling system needs to
    /// know. Environment-wide like the webhooks: the apps are not a company's.
    /// </summary>
    private async Task<PortalAnswer> HazardAsync(Ctx c, string m, string a2, string a3, IReadOnlyDictionary<string, string> query, CancellationToken ct)
    {
        var hooks = hazard!.Hooks!;
        if (m != "GET") return Fail(404, "NOT_FOUND", "No such call.");
        var names = (await hooks.HooksAsync(ct)).ToDictionary(h => h.ClientId, h => h.Name, StringComparer.OrdinalIgnoreCase);
        object Row(HazardRequest r) => new
        {
            r.RequestId, r.Client, clientName = names.GetValueOrDefault(r.Client, ""), r.Company, r.Store, r.Reference, r.Lines, r.State, r.CountId, r.ErrorCode, r.Message, r.Note,
            r.Received, r.Done, r.Direct, r.HttpStatus, r.Delivery, r.DeliveryTries, r.NextDelivery, r.Delivered, r.DeliveryError,
        };
        switch (a2, a3)
        {
            case ("requests", ""):
            {
                var all = await hooks.HistoryAsync("", (query.GetValueOrDefault("q") ?? "").Trim(), ct);
                var store = (query.GetValueOrDefault("store") ?? "").Trim();
                if (store.Length > 0) all = all.Where(r => r.Store.Equals(store, StringComparison.OrdinalIgnoreCase)).ToList();
                var state = query.GetValueOrDefault("state") ?? "";
                var list = state.Length == 0 ? all : all.Where(r => r.State == state).ToList();
                var size = int.TryParse(query.GetValueOrDefault("size"), out var z) ? Math.Clamp(z, 10, 500) : 50;
                var pages = Math.Max(1, (list.Count + size - 1) / size);
                var page = Math.Clamp(int.TryParse(query.GetValueOrDefault("page"), out var n) ? n : 1, 1, pages);
                return Ok(new
                {
                    rows = list.Skip((page - 1) * size).Take(size).Select(Row).ToList(), total = list.Count, page, pages, size, all = all.Count,
                    created = all.Count(r => r.State == HazardHooks.Created), queued = all.Count(r => r.State == HazardHooks.Queued),
                    failed = all.Count(r => r.State == HazardHooks.Failed), repeated = all.Count(r => r.State == HazardHooks.Repeated),
                    keptDays = cleanup is null ? 0 : (await cleanup.SetupAsync(c.Company, ct)).HazardRequestDays,
                });
            }
            case ("requests", _):
            {
                var r = await hooks.RequestAsync(a3, ct);
                if (r is null) return Fail(404, "NO_REQUEST", $"No request {a3}.");
                return Ok(new { request = Row(r), body = await hooks.BodyAsync(r.RequestId, ct), answer = r.Direct ? r.Answer : JsonSerializer.Serialize(HazardHooks.Payload(r), Json) });
            }
            case ("setup", ""):
            {
                var (configured, tenantId, audience) = hazard.Setup;
                return Ok(new
                {
                    configured, tenantId, audience, largeRequest = HazardHooks.LargeRequest,
                    apps = hazard.Clients.Order().Select(id => new { clientId = id, name = names.GetValueOrDefault(id, ""), webhook = names.ContainsKey(id) }).ToList(),
                });
            }
        }
        return Fail(404, "NOT_FOUND", "No such call.");
    }

    private async Task<PortalAnswer> Admin(Ctx c, string m, string[] p, PortalRequest req, CancellationToken ct)
    {
        if (!c.Access.Admin) return Fail(403, "NO_ACCESS", "Only portal admins can open this.");
        string At(int i) => i < p.Length ? p[i] : "";
        // The hub's pages (devices, users, menus, ...): HubAdmin.
        if (hub is not null && await hub.AdminAsync(Caller(c, req), m, p, req.Body, req.Query, ct) is { } answer) return answer;
        switch (At(1))
        {
            case "users" when m == "GET" && p.Length == 2:
            {
                var list = new List<object>();
                // Every sign-in state in one read (performance test 6 Dec 2026: one read per user, 5,000 users took 51 s).
                var states = await users.AllStatesAsync(ct);
                foreach (var u in (await users.ListAsync(c.Company, ct)).OrderBy(u => u.UserId))
                {
                    var s = states.GetValueOrDefault(u.UserId.Trim()) ?? new SignInState();
                    list.Add(new
                    {
                        userId = u.UserId, name = u.Name, active = u.Active, countSupervisor = u.CountSupervisor, portalAdmin = u.PortalAdmin,
                        warehouses = u.Warehouses, lockedUntil = s.LockedUntil > _clock() ? s.LockedUntil : null, lastSignIn = s.LastSignIn,
                    });
                }
                return Ok(list);
            }
            case "users" when m == "POST" && At(3) == "unlock":
                await users.UnlockAsync(At(2), ct);
                return Ok(new { });
            case "status" when m == "GET":
            {
                var all = await counts.ListAsync(c.Company, null, ct);
                return Ok(new
                {
                    countsOpen = all.Count(v => CountRules.IsOpen(v.State)),
                    journalsWaiting = all.Where(v => v.State == CountStates.JournalWaiting).Select(Summary).ToList(),
                    journalsFailed = all.Where(v => v.Header.JournalError.Length > 0).Select(v => new { countId = v.Header.CountId, error = v.Header.JournalError }).ToList(),
                    postedLast7Days = all.Count(v => v.Header.Posted > _clock().AddDays(-7)),
                });
            }
            // Data inquiry (1 Dec 2026): the item copy's rows, filtered, a page at a time.
            case "data" when m == "GET" && inquiry is not null:
            {
                var q = req.Query;
                var page = int.TryParse(q.GetValueOrDefault("page"), out var pg) ? pg : 0;
                var a = await inquiry.QueryAsync(defaultResource(), c.Company, q.GetValueOrDefault("area") ?? "ITEMS", q.GetValueOrDefault("q"),
                    q.GetValueOrDefault("category"), q.GetValueOrDefault("store"), page, ct,
                    int.TryParse(q.GetValueOrDefault("sort"), out var so) ? so : -1, q.GetValueOrDefault("dir") == "desc");
                return a is null ? Fail(409, "NO_ITEM_COPY", "The middleware has no copy of the items yet. Read them on the Data sync page first.") : Ok(a);
            }
            // Item sync (1 Dec 2026): the middleware's copy of the items, its snapshots, and Full / Incremental read for a store or all.
            // Each device's item syncs (portal: Devices, 2 Dec 2026).
            case "item-sync" when m == "GET" && At(2) == "devices" && sku is not null:
                return Ok(await sku.DeviceSyncsAsync(defaultResource(), c.Company, ct));
            case "item-sync" when m == "GET" && sku is not null:
                return Ok(await sku.StatusAsync(defaultResource(), c.Company, ct));
            case "item-sync" when m == "POST" && At(2) == "read" && sku is not null:
            {
                var body = JsonNode.Parse(req.Body.Length == 0 ? "{}" : req.Body) as JsonObject;
                var kind = body?["kind"]?.ToString() ?? "";
                if (kind is not ("full" or "incremental")) return Fail(400, "INVALID_REQUEST", "kind must be full or incremental.");
                var force = body?["force"]?.GetValue<bool>() == true;
                await sku.AskAsync(defaultResource(), c.Company, kind, body?["store"]?.ToString() ?? "", "portal: " + c.User.UserId, ct, force);
                return Ok(await sku.StatusAsync(defaultResource(), c.Company, ct));
            }
            // The item read schedule (3 Dec 2026): sync every, full sync every, warehouses and vendors every.
            case "item-sync" when m == "POST" && At(2) == "schedule" && sku is not null:
            {
                var body = JsonNode.Parse(req.Body.Length == 0 ? "{}" : req.Body) as JsonObject;
                static int Int(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : int.TryParse(n?.ToString(), out i) ? i : -1;
                // A time of day, minutes after midnight UTC (9 Dec 2026): blank or missing is any time; anything else not a number is -1 (refused).
                static int? AtOf(JsonNode? n) => n is null || n.ToString().Length == 0 ? null : n is JsonValue v && v.TryGetValue<int>(out var i) ? i : int.TryParse(n.ToString(), out i) ? i : -1;
                var problem = await sku.SaveScheduleAsync(defaultResource(), c.Company,
                    new Sku.SkuSchedule(Int(body?["syncMinutes"]), Int(body?["fullHours"]), Int(body?["mastersMinutes"]), AtOf(body?["syncAt"]), AtOf(body?["fullAt"]), AtOf(body?["mastersAt"])), ct);
                return problem is null ? Ok(await sku.StatusAsync(defaultResource(), c.Company, ct)) : Fail(400, "BAD_SCHEDULE", problem);
            }
            // How item changes are found (16 Dec 2026): row versions or modified dates.
            case "item-sync" when m == "POST" && At(2) == "method" && sku is not null:
            {
                var by = (JsonNode.Parse(req.Body.Length == 0 ? "{}" : req.Body) as JsonObject)?["rowVersions"] as JsonValue;
                if (by is null || !by.TryGetValue<bool>(out var rowVersions)) return Fail(400, "INVALID_REQUEST", "rowVersions must be true or false.");
                await sku.SetMethodAsync(defaultResource(), c.Company, rowVersions, "portal: " + c.User.UserId, ct);
                return Ok(await sku.StatusAsync(defaultResource(), c.Company, ct));
            }
            // Clear sync data (2 Dec 2026): the middleware's copies deleted; the next read starts afresh.
            case "item-sync" when m == "POST" && At(2) == "clear" && sku is not null:
            {
                var removed = await sku.ClearAsync(defaultResource(), c.Company, "portal: " + c.User.UserId, ct);
                var status = JsonSerializer.SerializeToNode(await sku.StatusAsync(defaultResource(), c.Company, ct), Json)!.AsObject();
                status["removed"] = removed;
                return Ok(status);
            }
            // Sync now: the page drives the read a step at a time (about 20 s a call) and shows its progress.
            case "item-sync" when m == "POST" && At(2) == "run" && sku is not null:
            {
                var ran = await sku.RunNowAsync(defaultResource(), c.Company, TimeSpan.FromSeconds(20), ct);
                var status = JsonSerializer.SerializeToNode(await sku.StatusAsync(defaultResource(), c.Company, ct), Json)!.AsObject();
                status["ranHere"] = ran;
                return Ok(status);
            }
            // Clean-up (moved from D365FO, 1 Dec 2026): what is kept, for how long, and Run now.
            case "push-status" when m == "GET" && push is not null:
                return Ok(await push.StatusAsync(c.Company, ct));
            case "cleanup" when m == "GET" && cleanup is not null:
                return Ok(await cleanup.SetupAsync(c.Company, ct));
            case "cleanup" when m == "POST" && At(2) == "run" && cleanup is not null:
                return Ok(new { result = await cleanup.RunAsync(c.Company, ct) });
            case "cleanup" when m == "POST" && p.Length == 2 && cleanup is not null:
            {
                var s = JsonSerializer.Deserialize<Cleanup.CleanupSetup>(req.Body, Json) ?? throw new JsonException();
                if (s.Problem() is { } problem) return Fail(400, "INVALID_REQUEST", problem);
                await cleanup.SaveAsync(c.Company, s, ct);
                return Ok(new { });
            }
            case "hazard" when hazard?.Hooks is not null:
                return await HazardAsync(c, m, At(2), At(3), req.Query, ct);
            // Hazard API webhooks (1 Dec 2026): environment-wide, one per calling app.
            case "webhooks" when hazard?.Hooks is not null:
                return await WebhooksAsync(c, m, At(2), At(3), req.Body, ct);
            // Count setup (user, 2 Dec 2026): D365FO's Inventory hub parameters, read-only here - journal name and
            // Allow posting per count type. ?fresh=1 asks D365FO again. No auto-post settings any more.
            // Count settings (user, 3 Dec 2026): the most recounts a bin may have, 5 unless changed.
            // Count rules (counting plan parts B and C, 18 Dec 2026): off until switched on; only portal admins change them.
            case "count-rules" when m == "GET" && At(2) == "":
                return Ok(await counts.RulesAsync(c.Company, ct));
            case "count-rules" when m == "POST" && At(2) == "":
            {
                var rules = JsonSerializer.Deserialize<RuleSetup>(req.Body.Length == 0 ? "{}" : req.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? new();
                if (await counts.SaveRulesAsync(c.Company, rules, c.User.UserId, ct) is { } problem) return Fail(400, "BAD_SETTING", problem);
                return Ok(await counts.RulesAsync(c.Company, ct));
            }
            // The reasons a difference can have (part C4); portal admins only, as the count rules.
            case "count-reasons" when reasons is not null && m == "GET":
                return Ok(new { setup = await reasons.SetupAsync(c.Company, ct), causes = ReasonSetup.CauseNames });
            case "count-reasons" when reasons is not null && m == "POST":
            {
                var setup = JsonSerializer.Deserialize<ReasonSetup>(req.Body.Length == 0 ? "{}" : req.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? new();
                return await reasons.SaveSetupAsync(c.Company, setup, c.User.UserId, ct) is { } problem ? Fail(400, "BAD_SETTING", problem)
                    : Ok(new { setup = await reasons.SetupAsync(c.Company, ct), causes = ReasonSetup.CauseNames });
            }
            case "count-rules" when m == "POST" && At(2) == "preview":
            {
                // What these limits would do to a count under review, before they are saved.
                var b = JsonNode.Parse(req.Body.Length == 0 ? "{}" : req.Body) as JsonObject ?? [];
                var rules = b["rules"]?.Deserialize<RuleSetup>(new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? new();
                if (rules.Problem() is { } problem) return Fail(400, "BAD_SETTING", problem);
                var id = (b["countId"]?.ToString() ?? "").ToUpperInvariant();
                return await counts.PreviewRulesAsync(c.Company, id, rules, ct) is { } preview ? Ok(preview) : Fail(404, "NO_COUNT", $"Count {id} was not found.");
            }
            // Suggested counts settings (phase 5): items per day and the stores it is on for; portal admins only.
            case "suggestion-setup" when suggestions is not null && m == "GET":
                return Ok(await suggestions.SetupAsync(c.Company, ct));
            case "suggestion-setup" when suggestions is not null && m == "POST":
            {
                var setup = JsonSerializer.Deserialize<SuggestionSetup>(req.Body.Length == 0 ? "{}" : req.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? new();
                if (await suggestions.SaveSetupAsync(c.Company, setup, ct) is { } problem) return Fail(400, "BAD_SETTING", problem);
                return Ok(await suggestions.SetupAsync(c.Company, ct));
            }
            case "count-settings" when m == "GET":
            {
                // The three reads together (Settings, 6 Dec 2026).
                var js = counts.JournalSettingsAsync(c.Company, ct);
                var mr = counts.MaxRecountsAsync(c.Company, ct);
                var ps = counts.PageSizeAsync(c.Company, ct);
                var (jl, jp, jd) = await js;
                return Ok(new { maxRecounts = await mr, limit = CountService.MaxRecountsLimit, defaultMaxRecounts = CountService.DefaultMaxRecounts,
                    pageSize = await ps, pageSizeMin = JournalLines.MinPageSize, pageSizeMax = JournalLines.MaxPageSize, defaultPageSize = JournalLines.DefaultPageSize,
                    journalLines = jl, journalParallel = jp, journalDifferencesOnly = jd, journalLinesMin = CountService.MinJournalLines, journalLinesMax = CountService.MaxJournalLines,
                    defaultJournalLines = CountService.DefaultJournalLines, parallelMax = CountService.MaxParallelParts, defaultParallel = CountService.DefaultParallelParts });
            }
            case "count-settings" when m == "POST":
            {
                var body = JsonNode.Parse(req.Body.Length == 0 ? "{}" : req.Body) as JsonObject;
                static int Int(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : int.TryParse(n?.ToString(), out i) ? i : -1;
                // Any of: max recounts per bin; lines per journal, journals written at once and differences only (4 Dec 2026).
                if (body?["maxRecounts"] is not null && await counts.SaveMaxRecountsAsync(c.Company, Int(body["maxRecounts"]), ct) is { } p1) return Fail(400, "BAD_SETTING", p1);
                if (body?["pageSize"] is not null && await counts.SavePageSizeAsync(c.Company, Int(body["pageSize"]), ct) is { } p0) return Fail(400, "BAD_SETTING", p0);
                if (body?["journalLines"] is not null || body?["journalParallel"] is not null || body?["journalDifferencesOnly"] is not null)
                {
                    var (jl, jp, jd) = await counts.JournalSettingsAsync(c.Company, ct);
                    var diff = body?["journalDifferencesOnly"] is JsonValue dv && dv.TryGetValue<bool>(out var db) ? db : jd;
                    if (await counts.SaveJournalSettingsAsync(c.Company, body?["journalLines"] is null ? jl : Int(body["journalLines"]),
                            body?["journalParallel"] is null ? jp : Int(body["journalParallel"]), ct, diff) is { } p2) return Fail(400, "BAD_SETTING", p2);
                }
                var (l2, p3, d2) = await counts.JournalSettingsAsync(c.Company, ct);
                return Ok(new { maxRecounts = await counts.MaxRecountsAsync(c.Company, ct), limit = CountService.MaxRecountsLimit, defaultMaxRecounts = CountService.DefaultMaxRecounts, journalLines = l2, journalParallel = p3, journalDifferencesOnly = d2, pageSize = await counts.PageSizeAsync(c.Company, ct) });
            }
            case "setup" when m == "GET":
            {
                // At most D365Wait (performance test 6 Dec 2026: a slow D365FO held the page 60 s, then 503). The read goes on and fills the cache.
                var read = counts.ParametersAsync(defaultResource(), c.Company, CancellationToken.None, fresh: req.Query.GetValueOrDefault("fresh") == "1");
                if (await Task.WhenAny(read, Task.Delay(D365Wait, ct)) != read)
                {
                    _ = read.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
                    return Fail(503, "D365_UNAVAILABLE", "D365FO is not answering right now, so its Inventory hub parameters could not be read. Try again in a minute.");
                }
                var rows = await read;
                if (rows is null) return Fail(503, "D365_UNAVAILABLE", "D365FO's Inventory hub parameters could not be read. Try again.");
                return Ok(new
                {
                    countJournals = rows.Select(r => new { countType = r.CountType, journalNameId = r.JournalNameId, journalName = r.JournalName, allowPosting = r.AllowPosting }).ToList(),
                    readAt = _clock(),
                });
            }
        }
        return Fail(404, "NOT_FOUND", "No such call.");
    }

    private static PortalCaller Caller(Ctx c, PortalRequest req) => new(c.User.UserId, c.Company, c.Access.Admin, c.Access.Stores, req.PublicBase);


    // ---------- sign-in ----------

    private async Task<PortalAnswer> SignIn(PortalRequest req, CancellationToken ct)
    {
        var b = JsonNode.Parse(string.IsNullOrWhiteSpace(req.Body) ? "{}" : req.Body) as JsonObject ?? [];
        var newPin = b["newPin"]?.ToString() ?? "";
        var r = newPin.Length > 0
            ? await users.ChangePinAndSignInAsync(b["userId"]?.ToString() ?? "", b["pin"]?.ToString() ?? "", newPin, ct)
            : await users.SignInAsync(b["userId"]?.ToString() ?? "", b["pin"]?.ToString() ?? "", ct);
        if (r.User is null) return Fail(r.ErrorCode == "LOCKED_OUT" ? 403 : 401, r.ErrorCode, r.Message);
        // MFA (user, 13 Dec 2026): the password only opens the second step; the session comes with the code.
        if (users.MfaOn)
        {
            var mfaToken = sessions.Issue("mfa:" + r.User.UserId, "mfa", _clock(), MfaStepLimit).Token;
            if (await users.MfaReadyAsync(r.User.UserId, ct)) return Ok(new { success = true, mfa = "code", mfaToken });
            var (key, uri) = await users.StartMfaSetupAsync(r.User.UserId, ct);
            return Ok(new { success = true, mfa = "setup", mfaToken, key, uri, issuer = UserDirectory.MfaIssuer });
        }
        return new PortalAnswer(200, new Dictionary<string, string> { ["Content-Type"] = "application/json", ["Set-Cookie"] = SessionCookie(r.User.UserId, _clock(), _clock()) },
            Ok(new { success = true, user = UserJson(r.User) }).Body);
    }

    /// <summary>The time from a right password to its authenticator code.</summary>
    public static readonly TimeSpan MfaStepLimit = TimeSpan.FromMinutes(5);

    /// <summary>The second step: the authenticator code for the user the password step vouched for.</summary>
    private async Task<PortalAnswer> SignInCode(PortalRequest req, CancellationToken ct)
    {
        if (!users.MfaOn) return Fail(404, "NOT_FOUND", "No such call.");
        var b = JsonNode.Parse(string.IsNullOrWhiteSpace(req.Body) ? "{}" : req.Body) as JsonObject ?? [];
        var s = sessions.Check(b["mfaToken"]?.ToString(), _clock());
        if (s is null || !s.DeviceId.StartsWith("mfa:", StringComparison.Ordinal) || s.Resource != "mfa")
            return Fail(401, "MFA_EXPIRED", "That took too long. Enter your user ID and password again.");
        var userId = s.DeviceId["mfa:".Length..];
        if (await users.LockedAsync(userId, ct)) return Fail(403, "LOCKED_OUT", "Too many wrong codes or passwords. Try again in 15 minutes, or ask an admin to unlock you.");
        // A recovery code in place of the 6-digit code (user, 13 Dec 2026), once an authenticator is set up.
        var r = await users.CheckMfaAsync(userId, b["code"]?.ToString() ?? "", allowRecovery: true, ct);
        if (!r.Ok)
            return await users.LockedAsync(userId, ct)
                ? Fail(403, "LOCKED_OUT", "Too many wrong codes. Try again in 15 minutes, or ask an admin to unlock you.")
                : Fail(401, "MFA_WRONG", "That code is not right. Enter the 6-digit code your authenticator app shows now, or one of your recovery codes.");
        var user = await users.CurrentAsync(userId, ct);
        if (user is null) return Fail(401, "NOT_SIGNED_IN", "You no longer have portal access.");
        // A first set-up ends with the recovery codes, shown this once. The fresh token (kept by the page, not in the
        // cookie) lets the user create codes or move to a new phone in the next minutes without another code.
        var codes = r.SetUpNow ? await users.NewRecoveryCodesAsync(userId, ct) : null;
        var fresh = sessions.Issue(FreshPrefix + user.UserId, FreshResource, _clock(), FreshLimit).Token;
        return new PortalAnswer(200, new Dictionary<string, string> { ["Content-Type"] = "application/json", ["Set-Cookie"] = SessionCookie(user.UserId, _clock(), _clock()) },
            Ok(new
            {
                success = true, user = UserJson(user), freshToken = fresh, recoveryCodes = codes,
                recoveryUsed = r.ByRecoveryCode, recoveryCodesLeft = codes?.Count ?? r.RecoveryCodesLeft, offerRecoveryCodes = r.OfferRecoveryCodes,
            }).Body);
    }

    private const string FreshPrefix = "mfafresh:", FreshResource = "mfafresh";
    /// <summary>How long after the code step the portal may change the user's MFA without asking for a code again.</summary>
    public static readonly TimeSpan FreshLimit = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The signed-in user's own MFA (user, 13 Dec 2026): GET me/mfa; POST me/recovery-codes (new codes, the old ones stop
    /// working); POST me/authenticator (a new phone: a new key, the old one works until) POST me/authenticator/confirm.
    /// Each change needs the current 6-digit code, or the fresh token from the code step. A wrong code answers 400, not
    /// 401: the page must not take it for a lost session.
    /// </summary>
    private async Task<PortalAnswer> MyMfa(string userId, string m, string[] p, PortalRequest req, CancellationToken ct)
    {
        if (!users.MfaOn) return Fail(404, "NOT_FOUND", "No such call.");
        string At(int i) => i < p.Length ? p[i] : "";
        if (m == "GET" && At(0) == "mfa" && p.Length == 1)
            return Ok(new { ready = await users.MfaReadyAsync(userId, ct), recoveryCodesLeft = await users.RecoveryCodesLeftAsync(userId, ct) });
        if (m != "POST") return Fail(404, "NOT_FOUND", "No such call.");
        var b = JsonNode.Parse(string.IsNullOrWhiteSpace(req.Body) ? "{}" : req.Body) as JsonObject ?? [];
        if (await users.LockedAsync(userId, ct)) return Fail(403, "LOCKED_OUT", "Too many wrong codes or passwords. Try again in 15 minutes, or ask an admin to unlock you.");
        if (At(0) == "authenticator" && At(1) == "confirm" && p.Length == 2)
            return await users.ConfirmNewAuthenticatorAsync(userId, b["code"]?.ToString() ?? "", ct)
                ? Ok(new { recoveryCodesLeft = await users.RecoveryCodesLeftAsync(userId, ct) })
                : await WrongCode(userId, "That code is not right. Enter the 6-digit code the authenticator app on your new phone shows now.", ct);
        if (!(At(0) == "recovery-codes" || At(0) == "authenticator") || p.Length != 1) return Fail(404, "NOT_FOUND", "No such call.");
        if (!await users.MfaReadyAsync(userId, ct)) return Fail(409, "MFA_NOT_SET_UP", "Set up your authenticator first: sign out and sign in again.");
        var fresh = sessions.Check(b["freshToken"]?.ToString(), _clock());
        var proven = fresh is not null && fresh.DeviceId == FreshPrefix + userId && fresh.Resource == FreshResource;
        if (!proven)
        {
            var code = b["code"]?.ToString() ?? "";
            if (code.Trim().Length == 0) return Fail(400, "MFA_CODE_NEEDED", "Enter the 6-digit code your authenticator app shows now.");
            if (!(await users.CheckMfaAsync(userId, code, allowRecovery: false, ct)).Ok)
                return await WrongCode(userId, "That code is not right. Enter the 6-digit code your authenticator app shows now. Each code works once, so after a sign-in wait for the next one.", ct);
        }
        if (At(0) == "recovery-codes") return Ok(new { recoveryCodes = await users.NewRecoveryCodesAsync(userId, ct) });
        var (key, uri) = await users.StartMfaSetupAsync(userId, ct);
        return Ok(new { key, uri, issuer = UserDirectory.MfaIssuer });
    }

    private async Task<PortalAnswer> WrongCode(string userId, string message, CancellationToken ct) => await users.LockedAsync(userId, ct)
        ? Fail(403, "LOCKED_OUT", "Too many wrong codes. Try again in 15 minutes, or ask an admin to unlock you.")
        : Fail(400, "MFA_WRONG", message);

    /// <summary>The signed-in user and when they signed in ("portal@unix seconds"; a session from before the 12-hour limit: now).</summary>
    private (string UserId, DateTimeOffset Started)? SignedIn(string? cookieHeader)
    {
        var token = (cookieHeader ?? "").Split(';').Select(x => x.Trim()).FirstOrDefault(x => x.StartsWith(CookieName + "=", StringComparison.Ordinal))?[(CookieName.Length + 1)..];
        var s = sessions.Check(token, _clock());
        if (s is null || !s.DeviceId.StartsWith("portal:", StringComparison.Ordinal)) return null;
        var started = s.Resource == "portal" ? _clock()
            : s.Resource.StartsWith("portal@", StringComparison.Ordinal) && long.TryParse(s.Resource["portal@".Length..], out var at) ? DateTimeOffset.FromUnixTimeSeconds(at) : (DateTimeOffset?)null;
        return started is { } st ? (s.DeviceId["portal:".Length..], st) : null;
    }

    /// <summary>
    /// The session cookie: it ends 30 minutes after the last use, and at the latest 12 hours after signing in
    /// (user, 6 Dec 2026: "add 30 min idle and 12 hour limit"). Both are in the signed token, not only the cookie.
    /// </summary>
    private string SessionCookie(string userId, DateTimeOffset started, DateTimeOffset usedAt)
    {
        var now = _clock();
        var ends = usedAt + IdleLimit < started + SessionLimit ? usedAt + IdleLimit : started + SessionLimit;
        var life = ends - now;
        if (life <= TimeSpan.Zero) return Cookie("", TimeSpan.Zero);
        return Cookie(sessions.Issue("portal:" + userId, "portal@" + started.ToUnixTimeSeconds(), now, life).Token, life);
    }

    private static string Cookie(string value, TimeSpan life) =>
        $"{CookieName}={value}; Path=/api/; HttpOnly; Secure; SameSite=Strict; Max-Age={(int)life.TotalSeconds}";

    private static object UserJson(PortalUser u) => new
    {
        userId = u.UserId, name = u.Name, defaultCompany = u.DefaultCompany,
        companies = u.Companies.ToDictionary(kv => kv.Key, kv => new { admin = kv.Value.Admin, stores = kv.Value.Stores, canPost = kv.Value.CanPost, countSupervisor = kv.Value.Counting }),
    };

    /// <summary>
    /// GET documents?kind&amp;store: the list. GET documents/pick/{warehouses|vendors|units|boms}. GET documents/{key}: one, with the
    /// journal's lines and cost from D365FO. POST documents: create. POST documents/{key}/post: post a journal.
    /// Any portal user sees their stores' documents; creating needs the module right, posting "Can post journals".
    /// </summary>
    private async Task<PortalAnswer> DocumentsAsync(Ctx c, string m, string[] p, PortalRequest req, CancellationToken ct)
    {
        var docs = documents!;
        bool May(string w) => MayUse(c, w);
        DocAnswer a;
        if (m == "GET" && p.Length == 1) a = await docs.ListAsync(c.Company, req.Query.GetValueOrDefault("kind") ?? "", May, req.Query.GetValueOrDefault("store") ?? "", ct);
        else if (m == "GET" && p.Length == 3 && p[1] == "pick") a = await docs.PickAsync(c.Company, p[2], req.Query, May, ct);
        else if (m == "GET" && p.Length == 2) a = await docs.DetailAsync(c.Company, p[1], May, ct);
        else if (m == "POST" && p.Length == 1)
            a = await docs.CreateAsync(c.Company, c.User.UserId, string.IsNullOrWhiteSpace(req.Body) ? [] : JsonNode.Parse(req.Body) as JsonObject ?? throw new JsonException(), May, ct);
        else if (m == "POST" && p.Length == 3 && p[2] == "post") a = await docs.PostAsync(c.Company, p[1], c.Access.CanPost, May, ct);
        else return Fail(404, "NOT_FOUND", "No such call.");
        return a.Code.Length == 0 ? Ok(a.Payload ?? new { }) : Fail(a.Status, a.Code, a.Message);
    }

    // ---------- saved counts: whoever can make counts in the store ----------

    private async Task<PortalAnswer> SavedCountsAsync(SavedCounts all, Ctx c, string m, string id, string op, JsonObject b, CancellationToken ct)
    {
        if (id.Length == 0 && m == "GET")
        {
            var mine = (await all.ListAsync(c.Company, ct)).Where(s => MayUse(c, s.Store)).ToList();
            var last = new CountView?[mine.Count];
            await Parallel.ForEachAsync(Enumerable.Range(0, mine.Count), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
                async (i, t) => last[i] = mine[i].LastCountId.Length > 0 ? await counts.ViewAsync(c.Company, mine[i].LastCountId, t) : null);
            return Ok(mine.Select((s, i) => new
            {
                id = s.Id, name = s.Name, store = s.Store, type = s.Type, location = s.Location, noBins = s.NoBins, bins = s.NoBins ? 0 : s.Bins.Count,
                items = s.Items.Count, categories = s.Categories, release = s.Release, dueHours = s.DueHours, repeat = s.Repeat, day = s.Day, at = s.At, timeZone = s.TimeZone,
                paused = s.Paused, next = s.Next, retryAt = s.RetryAt, message = s.Message, messageAt = s.MessageAt, updated = s.Updated, updatedBy = s.UpdatedBy,
                lastCountId = last[i] is null ? "" : s.LastCountId, lastMade = s.LastMade, lastState = last[i]?.State ?? "", lastOpen = SavedCounts.StillOpen(last[i]),
            }).ToList());
        }
        if (id.Length > 0)
        {
            if (await all.GetAsync(c.Company, id, ct) is not { } s || !MayUse(c, s.Store)) return Fail(404, "NO_SAVED_COUNT", "This saved count was not found. It may have been deleted.");
            if (m == "GET" && op.Length == 0)
                return Ok(new
                {
                    id = s.Id, name = s.Name, store = s.Store, type = s.Type, location = s.Location, noBins = s.NoBins, items = s.Items, categories = s.Categories,
                    bins = s.Bins.Select(x => new { binId = x.BinId, location = x.Location, description = x.Description, assignedTo = x.AssignedTo }),
                    release = s.Release, dueHours = s.DueHours, repeat = s.Repeat, day = s.Day, at = s.At, timeZone = s.TimeZone,
                });
            if (m == "POST" && op == "use") return Result(await all.UseAsync(c.Company, id, c.Actor, ct));
            if (m == "POST" && op == "pause") return Result(await all.PauseAsync(c.Company, id, b["paused"]?.GetValue<bool>() == true, c.Actor, ct));
            if (m == "POST" && op == "delete") return Result(await all.DeleteAsync(c.Company, id, ct));
        }
        if (m != "POST" || op.Length > 0) return Fail(404, "NOT_FOUND", "No such call.");
        string Text(string key) => (b[key]?.ToString() ?? "").Trim();
        int Number(string key) => int.TryParse(Text(key), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : Text(key).Length == 0 ? 0 : -1;
        var noBins = b["noBins"]?.GetValue<bool>() == true;
        var cycle = Text("type") == CountTypes.Cycle;
        var form = new SavedCount
        {
            Name = Text("name"), Store = Text("store").ToUpperInvariant(), Type = Text("type"), Location = Text("location"), NoBins = noBins,
            Bins = noBins ? Bins(b).Where(x => x.AssignedTo.Length > 0).ToList() : Bins(b),
            Items = cycle ? Strings(b["items"]).Distinct(StringComparer.OrdinalIgnoreCase).ToList() : [], Categories = cycle ? Strings(b["categories"]) : [],
            Release = b["release"]?.GetValue<bool>() == true, DueHours = Number("dueHours"), Repeat = Text("repeat"), Day = Number("day"), At = Number("at"), TimeZone = Text("timeZone"),
        };
        if (form.Store.Length == 0) return Fail(400, "NO_STORE", "Choose a store.");
        if (!MayUse(c, form.Store)) return Fail(403, "NO_ACCESS", $"You can't make counts in {form.Store}.");
        return Result(await all.SaveAsync(c.Company, id, form, c.Actor, ct));
    }

    // ---------- helpers ----------

    private static bool MayUse(Ctx c, string storeId) =>
        c.Access.Admin || c.Access.Stores.Contains("*") || c.Access.Stores.Contains(storeId, StringComparer.OrdinalIgnoreCase);

    private async Task<IReadOnlyList<CountView>> Visible(Ctx c, string? storeId, CancellationToken ct) =>
        (await counts.ListAsync(c.Company, string.IsNullOrWhiteSpace(storeId) ? null : storeId.Trim().ToUpperInvariant(), ct)).Where(v => MayUse(c, v.Header.Store)).ToList();

    private async Task<List<object>> Stores(Ctx c, CancellationToken ct)
    {
        IEnumerable<string> ids = c.Access.Stores.Where(s => s != "*");
        if (c.Access.Admin || c.Access.Stores.Contains("*"))
        {
            var fromUsers = (await users.ListAsync(c.Company, ct)).SelectMany(u => u.Warehouses);
            var fromCounts = (await counts.ListAsync(c.Company, null, ct)).Select(v => v.Header.Store);
            ids = ids.Concat(fromUsers).Concat(fromCounts);
        }
        // With each store's name, for every portal user (the header's store filter; user, 1 Dec 2026).
        var names = hub is null ? new Dictionary<string, string>() : await hub.StoreNamesAsync(c.Company, ct);
        return ids.Select(s => s.ToUpperInvariant()).Distinct().Order(StringComparer.Ordinal)
            .Select(s => (object)new { id = s, name = names.GetValueOrDefault(s) ?? "" }).ToList();
    }

    private static List<string> Strings(JsonNode? n) =>
        n is JsonArray a ? a.Select(x => x?.ToString().Trim() ?? "").Where(x => x.Length > 0).ToList() : [];

    /// <summary>A store's items for a cycle count: categories, search, item numbers checked, and how many a choice makes.</summary>
    private async Task<PortalAnswer> ItemsAsync(Ctx c, string m, string[] p, PortalRequest req, CancellationToken ct)
    {
        var b = m == "POST" && !string.IsNullOrWhiteSpace(req.Body) ? JsonNode.Parse(req.Body) as JsonObject ?? throw new JsonException() : [];
        var storeId = ((m == "POST" ? b["store"]?.ToString() : req.Query.GetValueOrDefault("store")) ?? "").Trim().ToUpperInvariant();
        if (!MayUse(c, storeId)) return Fail(403, "NO_ACCESS", $"You can't make counts in {storeId}.");
        var all = catalog is null ? null : await catalog.ItemsAsync(defaultResource(), c.Company, storeId, ct);
        if (all is null) return Fail(409, "NO_ITEM_COPY", "The middleware has no copy of the items yet. Read them on the Data sync page first.");
        var op = p.Length > 1 ? p[1] : "";
        switch (p[0], op, m)
        {
            case ("item-categories", "", "GET"):
                return Ok(ItemPicks.Categories(all).Select(x => new { category = x.Category, items = x.Items }).ToList());
            case ("items", "", "GET"):
                return Ok(ItemPicks.Search(all, req.Query.GetValueOrDefault("q") ?? "").Select(ItemJson).ToList());
            // The item list (9 Dec 2026): one page of the matching items, or every match (up to MaxItems) for "Select all matching".
            case ("items", "list", "GET"):
            {
                var match = ItemPicks.Matching(all, req.Query.GetValueOrDefault("q") ?? "");
                if (req.Query.GetValueOrDefault("all") == "1")
                    return Ok(new { rows = match.Take(ItemPicks.MaxItems).Select(ItemJson).ToList(), total = match.Count, max = ItemPicks.MaxItems });
                var size = int.TryParse(req.Query.GetValueOrDefault("size"), out var z) && z is >= 10 and <= 500 ? z : 50;
                var pages = Math.Max(1, (match.Count + size - 1) / size);
                var page = Math.Clamp(int.TryParse(req.Query.GetValueOrDefault("page"), out var pg) ? pg : 1, 1, pages);
                return Ok(new { rows = match.Skip((page - 1) * size).Take(size).Select(ItemJson).ToList(), total = match.Count, page, pages, size });
            }
            case ("items", "lookup", "POST"):
            {
                var (found, notFound) = ItemPicks.Lookup(all, Strings(b["ids"]));
                return Ok(new { found = found.Select(ItemJson).ToList(), notFound });
            }
            case ("items", "preview", "POST"):
                return Ok(new { items = ItemPicks.Resolve(all, Strings(b["items"]), Strings(b["categories"])).Count, max = ItemPicks.MaxItems });
            default:
                return Fail(404, "NOT_FOUND", "No such call.");
        }
    }

    private static object ItemJson(CatalogItem i) => new { itemId = i.ItemId, name = i.Name, category = i.Category };

    private static List<BinInput> Bins(JsonObject b) =>
        (b["bins"] as JsonArray ?? []).Select(x => new BinInput(x?["binId"]?.ToString() ?? "", x?["location"]?.ToString() ?? "", x?["description"]?.ToString() ?? "", (x?["assignedTo"]?.ToString() ?? "").Trim().ToUpperInvariant())).ToList();

    private Task<List<HubUser>> CountersAsync(string company, string store, CancellationToken ct) => Counters.InStoreAsync(users, company, store, ct);

    private async Task<PortalAnswer?> NotACounter(string company, string store, IEnumerable<string> asked, CancellationToken ct)
    {
        var ids = asked.Where(a => a.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (ids.Count == 0) return null;
        var can = (await CountersAsync(company, store, ct)).Select(u => u.UserId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var not = ids.Where(i => !can.Contains(i)).ToList();
        return not.Count == 0 ? null : Fail(400, "NOT_A_COUNTER", $"Can't count in {store}: {string.Join(", ", not)}. A counter needs this store, the count module and device sign-in.");
    }

    public static object Summary(CountView v)
    {
        var live = v.Bins.Where(b => !b.IsDeleted).ToList();
        int N(string s) => live.Count(b => b.State == s);
        return new
        {
            countId = v.Header.CountId, company = v.Header.Company, store = v.Header.Store, type = v.Header.Type, description = v.Header.Description,
            location = v.Header.Location, noBins = v.Header.NoBins, due = v.Header.Due, created = v.Header.Created, createdBy = v.Header.CreatedBy, state = v.State,
            released = v.Header.Released, hold = v.Header.Hold, externalRef = v.Header.ExternalRef, requested = v.Header.Requested, itemCount = v.Header.ItemCount, categories = v.Header.Categories, journalId = v.Header.JournalId, journalError = v.Header.JournalError, journalStopped = v.Header.JournalStopped, journalTries = v.Header.JournalTries, journalNextTry = v.Header.JournalNextTry, posted = v.Header.Posted, postRequested = v.Header.PostRequested,
            journals = v.Header.Journals.Select(j => new { part = j.Part, journalId = j.JournalId, lines = j.Lines, journalLines = j.JournalLines, error = j.Error, written = j.Written, posted = j.Posted, missing = j.Missing }).ToList(),
            // Progress (user, 4 Dec 2026): someone is writing or posting the journals now, and whether only differences go to D365FO.
            journalWorking = v.Header.WorkingUntil is { } wu && wu > DateTimeOffset.UtcNow, differencesOnly = v.Header.JournalDifferencesOnly,
            binCounts = new
            {
                total = live.Count, notStarted = N(BinStates.NotStarted), counting = N(BinStates.Counting), counted = N(BinStates.Counted), empty = N(BinStates.Empty),
                recount = N(BinStates.RecountRequested), accepted = N(BinStates.Accepted), deleted = v.Bins.Count(b => b.IsDeleted),
            },
            varianceLines = live.Sum(b => (b.Accepted ?? b.Latest)?.VarianceLines ?? 0),
            // Differences nobody has decided yet (the Overview's "Items that need you"): bins counted, not accepted.
            undecidedLines = v.State is CountStates.Posted or CountStates.Cancelled ? 0 : live.Where(b => b.State == BinStates.Counted).Sum(b => b.Latest?.VarianceLines ?? 0),
            recountBins = live.Where(b => b.State == BinStates.RecountRequested).Select(b => v.Header.NoBins ? CountRules.PlaceOf(v.Header, b) : b.BinId).ToList(),
        };
    }

    private static object BinJson(CountBin b) => new
    {
        binId = b.BinId, location = b.Location, description = b.Description, state = b.State, claimedBy = b.ClaimedBy, acceptedVersion = b.AcceptedVersion, acceptedByRules = b.AcceptedByRules, recountItems = b.RecountItems,
        assignedTo = b.AssignedTo, recountAskedBy = b.RecountAskedBy, deletedBy = b.DeletedBy,
        claimedAt = b.ClaimedAt, progressLines = b.ProgressLines, progressQuantity = b.ProgressQuantity, progressAt = b.ProgressAt,
        versions = b.Versions.Select(v => new
        {
            number = v.Number, countedBy = v.CountedBy, deviceId = v.DeviceId, submitted = v.Submitted, empty = v.Empty, lineCount = v.LineCount,
            quantity = v.Quantity, isRecount = v.IsRecount, itemsRecounted = v.ItemsRecounted, location = v.Location, varianceLines = v.VarianceLines, value = v.Value, varianceValue = v.VarianceValue,
        }).ToList(),
    };

    /// <summary>
    /// A count's journal lines - its accepted totals per stock key with D365FO on-hand, plus a cycle count's items
    /// nobody found as 0 - kept a minute per count and bin state, so paging through a large count reads them once.
    /// </summary>
    private async Task<List<JournalLineRow>> JournalRowsAsync(string company, string countId, CountView view, bool fresh, CancellationToken ct)
    {
        var key = $"{company}|{countId}";
        var sig = JournalSig(view);
        if (!fresh && RowCache.TryGetValue(key, out var hit) && hit.Sig == sig && DateTimeOffset.UtcNow - hit.At < RowCacheFor) { Said("memory"); return hit.Rows; }
        // One build per count at a time: requests arriving together wait for it instead of each reading every bin's lines.
        var gate = BuildGates.GetOrAdd("J|" + key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (!fresh && RowCache.TryGetValue(key, out hit) && hit.Sig == sig && DateTimeOffset.UtcNow - hit.At < RowCacheFor) { Said("memory"); return hit.Rows; }
            if (!fresh && await StoredRowsAsync<JournalLineRow>(JournalFile, key, sig, ct) is { } stored)
            {
                Said("file");
                RowCache[key] = (sig, DateTimeOffset.UtcNow, stored);
                Trim(RowCache, r => r.Count);
                return stored;
            }
            var built = await BuildJournalRowsAsync(company, countId, view, key, sig, ct);
            Said("built");
            StoreRows(JournalFile, key, sig, built);
            return built;
        }
        finally { gate.Release(); }
    }

    private async Task<List<JournalLineRow>> BuildJournalRowsAsync(string company, string countId, CountView view, string key, string sig, CancellationToken ct)
    {
        var (_, totals) = await counts.JournalTotalsAsync(company, countId, ct);
        var rows = totals.Select(t =>
        {
            var k = t.Value.Key;
            return new JournalLineRow(k.ItemId, k.ConfigId, k.InventSizeId, k.InventColorId, k.InventStyleId, k.InventBatchId, k.InventSerialId, k.WMSLocationId,
                t.Value.Quantity, k.OnHand, k.UnitCost, t.Value.Bins.Distinct().ToList(), false);
        }).ToList();
        // Stock nobody found goes to the journal as 0: a cycle count's items, a wall-to-wall count's D365FO stock in its bins' locations.
        var notFound = await counts.NotFoundLinesAsync(view.Header, view.Bins, totals.Values.Select(t => t.Key).ToList(), live: true, ct) ?? [];
        // Their on-hand, cost and name for the not-found grid (user, 7 Dec 2026): one batched read, kept with the rows.
        var zeroKeys = notFound.Select(z => z.Key).ToList();
        var held = zeroKeys.Count == 0 ? [] : await counts.OnHandOfAsync(view.Header, zeroKeys, ct);
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (catalog is not null && zeroKeys.Count > 0)
        {
            var ids = zeroKeys.Select(k => k.ItemId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var i in await catalog.ItemsAsync(view.Header.Resource, company, view.Header.Store, ct) ?? [])
                if (ids.Contains(i.ItemId) && !names.ContainsKey(i.ItemId)) names[i.ItemId] = i.Name ?? "";
        }
        // An item counted by batch: its line of 0 is the rest of its stock there, so the batches counted come off.
        var countedThere = rows.Where(r => r.OnHand is not null).GroupBy(r => $"{r.WMSLocationId.Trim()}|{r.ItemId.Trim()}", StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Sum(r => r.OnHand!.Value), StringComparer.OrdinalIgnoreCase);
        rows.AddRange(notFound.Select(z =>
        {
            decimal? onHand = null; decimal? cost = null;
            if (held is not null && held.TryGetValue(z.Key.StockKey, out var h))
            {
                cost = h.UnitCost;
                onHand = h.OnHand - countedThere.GetValueOrDefault($"{z.Key.WMSLocationId.Trim()}|{z.Key.ItemId.Trim()}");
            }
            return new JournalLineRow(z.Key.ItemId, "", "", "", "", "", "", z.Key.WMSLocationId, 0m, onHand, cost, [], true, names.GetValueOrDefault(z.Key.ItemId, ""));
        }));
        rows = rows.OrderBy(x => x.ItemId, StringComparer.Ordinal).ThenBy(x => x.WMSLocationId, StringComparer.Ordinal).ToList();
        RowCache[key] = (sig, DateTimeOffset.UtcNow, rows);
        Trim(RowCache, r => r.Count);
        return rows;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Sig, DateTimeOffset At, List<JournalLineRow> Rows)> RowCache = new();

    /// <summary>Items by location's rows - the latest round of every live bin, with item names - kept a minute per count and bin state.</summary>
    private async Task<List<LocationItemRow>> LocationRowsAsync(string company, string countId, CountView view, bool fresh, CancellationToken ct)
    {
        var key = $"{company}|{countId}";
        var sig = LocationSig(view);
        if (!fresh && LocCache.TryGetValue(key, out var hit) && hit.Sig == sig && DateTimeOffset.UtcNow - hit.At < RowCacheFor) { Said("memory"); return hit.Rows; }
        var gate = BuildGates.GetOrAdd("L|" + key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (!fresh && LocCache.TryGetValue(key, out hit) && hit.Sig == sig && DateTimeOffset.UtcNow - hit.At < RowCacheFor) { Said("memory"); return hit.Rows; }
            if (!fresh && await StoredRowsAsync<LocationItemRow>(LocationFile, key, sig, ct) is { } stored)
            {
                Said("file");
                LocCache[key] = (sig, DateTimeOffset.UtcNow, stored);
                Trim(LocCache, r => r.Count);
                return stored;
            }
            var built = await BuildLocationRowsAsync(company, countId, view, key, sig, ct);
            Said("built");
            StoreRows(LocationFile, key, sig, built);
            return built;
        }
        finally { gate.Release(); }
    }

    private async Task<List<LocationItemRow>> BuildLocationRowsAsync(string company, string countId, CountView view, string key, string sig, CancellationToken ct)
    {
        var live = LocationItems.LiveBins(view.Bins);
        var want = live.Where(b => b.Shown is { Empty: false }).ToList();
        var got = new System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyList<CountLine>>();
        await CountService.Each(want, async (b, t) => got[b.BinId] = await store.GetLinesAsync(company, countId, b.BinId, b.Shown!.Number, t), ct);
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (catalog is not null && !got.IsEmpty)
        {
            var ids = got.Values.SelectMany(l => l).Select(l => l.ItemId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var i in await catalog.ItemsAsync(view.Header.Resource, company, view.Header.Store, ct) ?? [])
                if (ids.Contains(i.ItemId) && !names.ContainsKey(i.ItemId)) names[i.ItemId] = i.Name ?? "";
        }
        var rows = LocationItems.Build(want.Select(b => (b, got[b.BinId])), names);
        LocCache[key] = (sig, DateTimeOffset.UtcNow, rows);
        Trim(LocCache, r => r.Count);
        return rows;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Sig, DateTimeOffset At, List<LocationItemRow> Rows)> LocCache = new();
    // Kept while no bin changes (the signature holds every bin's ETag), at most 30 minutes (performance test 6 Dec 2026:
    // a 500,000-line count took 10-25 s for every page once the 1-minute copy ran out).
    private static readonly TimeSpan RowCacheFor = TimeSpan.FromMinutes(30);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> BuildGates = new();
    /// <summary>Where this request's count rows came from (memory, file or built), shown in Server-Timing.</summary>
    private static readonly AsyncLocal<System.Runtime.CompilerServices.StrongBox<string?>?> RowSource = new();
    private static void Said(string from) { if (RowSource.Value is { } box) box.Value = from; }

    // ---------- the stored copy of a big count's rows (user, 6 Dec 2026: "add the stored copy for first open of big counts") ----------
    // The rows as built, gzipped JSON in the hub container with the bins' signature: the first open on any instance reads
    // one file instead of every bin's lines (a 500,000-line count took 12-36 s to build). A changed bin changes the
    // signature, so an old file is never used; it is written over at the next build.

    public const string JournalFile = "journal", LocationFile = "locations", JournalFirstFile = "journal-first", LocationFirstFile = "locations-first";
    /// <summary>Every stored file of a count, for the clean-up.</summary>
    public static readonly string[] RowFiles = [JournalFile, LocationFile, JournalFirstFile, LocationFirstFile];

    // "2|": rows from before the not-found on-hand (7 Dec 2026) are built again.
    private static string JournalSig(CountView view) => "2|" + string.Join(",", view.Bins.Select(b => b.BinId + ":" + b.ETag + ":" + b.AcceptedVersion));
    // "2|": rows from before an accepted earlier round was shown (16 Dec 2026) are built again.
    private static string LocationSig(CountView view) => "2|" + string.Join(",", view.Bins.Select(b => b.BinId + ":" + b.ETag));

    // ---------- the first page as answered, with its summary ----------
    // A big count's first open on an instance without its rows answers the page the screen opens on from a small file
    // (the answer as sent, a few KB) and loads the rows behind it for the next pages: reading the full copy of a
    // 500,000-line count still took 3-7 s. Same signature rule as the full copy.

    /// <summary>The signature when the rows are not in memory here (the shortcut is worth it); null when they are.</summary>
    private static string? FirstPageShortcut<T>(System.Collections.Concurrent.ConcurrentDictionary<string, (string Sig, DateTimeOffset At, List<T> Rows)> cache, string key, string sig) =>
        cache.TryGetValue(key, out var hit) && hit.Sig == sig && DateTimeOffset.UtcNow - hit.At < RowCacheFor ? null : sig;

    private sealed record FirstPage(string Sig, int Size, int DefaultSize, string Body);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> FirstStored = new();

    private async Task<byte[]?> FirstPageAsync(string kind, string key, string sig, int size, int defaultSize, CancellationToken ct)
    {
        if (rowFiles is null) return null;
        try
        {
            var file = await rowFiles.GetAsync(RowsPath(kind, key), ct);
            if (file is null) return null;
            await using var zip = new System.IO.Compression.GZipStream(new MemoryStream(file.Value.Data), System.IO.Compression.CompressionMode.Decompress);
            var first = await JsonSerializer.DeserializeAsync<FirstPage>(zip, cancellationToken: ct);
            if (first is null || first.Sig != SigHash(sig) || first.Size != size || first.DefaultSize != defaultSize) return null;
            Said("first page");
            return System.Text.Encoding.UTF8.GetBytes(first.Body);
        }
        catch (Exception e) when (e is not OperationCanceledException) { return null; }
    }

    /// <summary>Kept once per signature, for counts big enough to have the full copy too.</summary>
    private void StoreFirstPage(string kind, string key, string sig, int size, int defaultSize, int rows, object answer)
    {
        if (rowFiles is null || rows < StoreRowsFrom) return;
        var mark = $"{SigHash(sig)}|{size}|{defaultSize}";
        if (FirstStored.TryGetValue(kind + "|" + key, out var had) && had == mark) return;
        FirstStored[kind + "|" + key] = mark;
        var body = JsonSerializer.Serialize(answer, Json);
        _ = Task.Run(async () =>
        {
            try
            {
                using var buffer = new MemoryStream();
                await using (var zip = new System.IO.Compression.GZipStream(buffer, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
                    await JsonSerializer.SerializeAsync(zip, new FirstPage(SigHash(sig), size, defaultSize, body));
                await rowFiles.PutAsync(RowsPath(kind, key), buffer.ToArray(), "application/gzip", CancellationToken.None);
            }
            catch (Exception) { FirstStored.TryRemove(kind + "|" + key, out _); }
        });
    }

    /// <summary>Loads a count's rows into memory behind an answer already sent; a failure only means the next page loads them.</summary>
    private static void WarmUp(Func<Task> load) => _ = Task.Run(async () => { try { await load(); } catch (Exception) { } });

    private static PortalAnswer Answer(byte[] json) => new(200, new Dictionary<string, string> { ["Content-Type"] = "application/json" }, json);

    /// <summary>Where a count's stored rows are: count-rows/COMPANY/COUNT/kind.json.gz.</summary>
    public static string RowsPath(string kind, string company, string countId) => $"count-rows/{company.ToUpperInvariant()}/{countId.ToUpperInvariant()}/{kind}.json.gz";
    private static string RowsPath(string kind, string key) => RowsPath(kind, key[..key.IndexOf('|')], key[(key.IndexOf('|') + 1)..]);
    private static string SigHash(string sig) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sig)));
    private sealed record StoredRows<T>(string Sig, List<T> Rows);
    /// <summary>Counts smaller than this build quickly from their lines: no file.</summary>
    public static int StoreRowsFrom { get; set; } = 20_000;

    private async Task<List<T>?> StoredRowsAsync<T>(string kind, string key, string sig, CancellationToken ct)
    {
        if (rowFiles is null) return null;
        try
        {
            var file = await rowFiles.GetAsync(RowsPath(kind, key), ct);
            if (file is null) return null;
            await using var zip = new System.IO.Compression.GZipStream(new MemoryStream(file.Value.Data), System.IO.Compression.CompressionMode.Decompress);
            var stored = await JsonSerializer.DeserializeAsync<StoredRows<T>>(zip, cancellationToken: ct);
            return stored is not null && stored.Sig == SigHash(sig) ? stored.Rows : null;
        }
        catch (Exception e) when (e is not OperationCanceledException) { return null; } // unreadable: built again
    }

    /// <summary>Written in the background; a failure only means the next first open builds again.</summary>
    private void StoreRows<T>(string kind, string key, string sig, List<T> rows)
    {
        if (rowFiles is null || rows.Count < StoreRowsFrom) return;
        _ = Task.Run(async () =>
        {
            try
            {
                using var buffer = new MemoryStream();
                await using (var zip = new System.IO.Compression.GZipStream(buffer, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
                    await JsonSerializer.SerializeAsync(zip, new StoredRows<T>(SigHash(sig), rows));
                await rowFiles.PutAsync(RowsPath(kind, key), buffer.ToArray(), "application/gzip", CancellationToken.None);
            }
            catch (Exception) { /* built again next time */ }
        });
    }
    /// <summary>Rows kept per cache, all counts together: the oldest counts go first past it (an instance has 2 GB).</summary>
    public const int CacheRows = 1_500_000;

    private static void Trim<T>(System.Collections.Concurrent.ConcurrentDictionary<string, (string Sig, DateTimeOffset At, List<T> Rows)> cache, Func<List<T>, int> size)
    {
        var total = cache.Values.Sum(v => size(v.Rows));
        foreach (var old in cache.OrderBy(k => k.Value.At).ToList())
        {
            if (total <= CacheRows || cache.Count <= 1) break;
            if (cache.TryRemove(old.Key, out var gone)) total -= size(gone.Rows);
        }
    }

    private static PortalAnswer Ok(object payload) =>
        new(200, new Dictionary<string, string> { ["Content-Type"] = "application/json" }, JsonSerializer.SerializeToUtf8Bytes(payload, Json));

    private static PortalAnswer Result(CountResult r, bool conflict = false)
    {
        if (r.Success) return Ok(r.Payload ?? new { });
        var status = r.ErrorCode is "NO_COUNT" or "NO_BIN" or "NO_VERSION" or "NO_SAVED_COUNT" ? 404 : conflict ? 409 : 400;
        return Fail(status, r.ErrorCode, r.Message, r.Payload);
    }

    private static PortalAnswer Fail(int status, string code, string message, object? payload = null, bool clearCookie = false)
    {
        var headers = new Dictionary<string, string> { ["Content-Type"] = "application/json" };
        if (clearCookie) headers["Set-Cookie"] = Cookie("", TimeSpan.Zero);
        return new(status, headers, JsonSerializer.SerializeToUtf8Bytes(new { success = false, errorCode = code, message, payload }, Json));
    }
}
