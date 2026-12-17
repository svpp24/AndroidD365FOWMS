// Our own Dataverse tables (solution InventoryHub, powerapps/dataverse/build_solution.py), as the sync needs them.
// IDataverse is what the sync sees; DataverseClient is the Web API behind it. Signed in with the Function App's
// system-assigned identity, which must be an application user in the environment: no secret.
//
// Rows are written by their Name (hsmo_name, a unique key) with UpsertMultiple. Dataverse does not take some characters
// in a key (/ < > * % & : \ ? +; a barcode or a size can hold them), so those rows are looked up by name first and then
// created or updated by their ID. A bulk call is all or nothing: one that is refused is halved until the bad row is alone.
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Azure.Core;
using Azure.Identity;
using HsMobileOps.TokenFunction.Counting;

namespace HsMobileOps.TokenFunction.Dataverse;

/// <summary>A row to write: its Name and its columns (logical names without the prefix; null clears).</summary>
public sealed record DataverseRow(string Name, IReadOnlyDictionary<string, object?> Values);

/// <summary>A closed or empty bin a worker sent. CreatedBy is Dataverse's own record of who made the row.</summary>
public sealed record Submission(Guid Id, string SubmissionId, Guid CreatedBy, string Company, string CountNumber, string BinId, string Location,
    string ClaimId, bool IsEmpty, int? LineCount, string DeviceId);

public interface IDataverse
{
    /// <summary>Adds or changes rows by Name. Answers the rows Dataverse refused, with its reason; throws DataverseException when it can't be used now.</summary>
    Task<IReadOnlyDictionary<string, string>> UpsertAsync(string table, IReadOnlyList<DataverseRow> rows, CancellationToken ct);
    /// <summary>Submissions with Send state Waiting, oldest first.</summary>
    Task<IReadOnlyList<Submission>> WaitingAsync(CancellationToken ct);
    /// <summary>A submission's lines made by the same person, in the order counted, without the removed ones.</summary>
    Task<IReadOnlyList<CountLine>> LinesAsync(string submissionId, Guid createdBy, CancellationToken ct);
    /// <summary>The Microsoft sign-in name (UPN) of a Dataverse user; blank when it has none.</summary>
    Task<string> AccountAsync(Guid userId, CancellationToken ct);
    Task AnswerAsync(Guid submission, bool posted, string errorCode, string message, DateTimeOffset at, CancellationToken ct);
}

/// <summary>Dataverse can't be used now (busy, no rights, not reached): the run stops and the next one carries on.</summary>
public sealed class DataverseException(string message, HttpStatusCode? status = null) : Exception(message)
{
    public HttpStatusCode? Status => status;
}

public sealed partial class DataverseClient(Uri environment, TokenCredential credential, HttpClient http, Func<TimeSpan, CancellationToken, Task>? wait = null) : IDataverse
{
    public const string Prefix = "hsmo_";
    public const int MaxRefused = 20;
    private const int RowsPerCall = 500, NamesPerLookup = 25, Tries = 5;
    /// <summary>Asked to wait longer than this: the run stops instead, and the next one carries on.</summary>
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(60);
    private readonly TokenRequestContext _scope = new([environment.GetLeftPart(UriPartial.Authority) + "/.default"]);
    private readonly Func<TimeSpan, CancellationToken, Task> _wait = wait ?? Task.Delay;

    /// <summary>The environment from DATAVERSE_URL; null when the setting is blank (the sync is off).</summary>
    public static Uri? EnvironmentFrom(string? setting)
    {
        if (string.IsNullOrWhiteSpace(setting)) return null;
        return Uri.TryCreate(setting.Trim(), UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps ? u
            : throw new InvalidOperationException("DATAVERSE_URL must be the environment's https address, such as https://contoso.crm4.dynamics.com.");
    }

    public static TokenCredential Identity() => new ManagedIdentityCredential(ManagedIdentityId.SystemAssigned);

    // ---------- writing ----------

    /// <summary>Names that are sent as a key in UpsertMultiple; any other is looked up first.</summary>
    [GeneratedRegex(@"^[A-Za-z0-9 |_.@-]+$")]
    private static partial Regex KeySafe();

    public async Task<IReadOnlyDictionary<string, string>> UpsertAsync(string table, IReadOnlyList<DataverseRow> rows, CancellationToken ct)
    {
        var refused = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in rows.Chunk(RowsPerCall))
        {
            var safe = chunk.Where(r => KeySafe().IsMatch(r.Name)).ToList();
            var byId = chunk.Where(r => !KeySafe().IsMatch(r.Name)).ToList();
            // Refused as a whole: the same rows by ID, which also finds the row that is wrong.
            if (safe.Count > 0 && await BulkAsync(table, "UpsertMultiple", safe, r => ("@odata.id", $"{Prefix}{table}s({Prefix}name='{r.Name}')"), ct) is not null)
                byId.AddRange(safe);
            if (byId.Count == 0) continue;
            var ids = await IdsAsync(table, byId.Select(r => r.Name), ct);
            await EachAsync(table, "CreateMultiple", byId.Where(r => !ids.ContainsKey(r.Name)).ToList(), r => (Prefix + "name", r.Name), refused, ct);
            await EachAsync(table, "UpdateMultiple", byId.Where(r => ids.ContainsKey(r.Name)).ToList(), r => ($"{Prefix}{table}id", ids[r.Name]), refused, ct);
        }
        return refused;
    }

    private async Task EachAsync(string table, string action, List<DataverseRow> rows, Func<DataverseRow, (string, string)> key, Dictionary<string, string> refused, CancellationToken ct)
    {
        if (rows.Count == 0 || await BulkAsync(table, action, rows, key, ct) is not { } why) return;
        if (rows.Count == 1)
        {
            refused[rows[0].Name] = why;
            // Not a row or two: the table itself doesn't fit (a column missing, for example).
            if (refused.Count > MaxRefused) throw new DataverseException($"Dataverse refused more than {MaxRefused} rows of {Prefix}{table}: {why}", HttpStatusCode.BadRequest);
            return;
        }
        var half = rows.Count / 2;
        await EachAsync(table, action, rows[..half], key, refused, ct);
        await EachAsync(table, action, rows[half..], key, refused, ct);
    }

    /// <summary>One bulk call; null when it went through, else why the rows were refused.</summary>
    private async Task<string?> BulkAsync(string table, string action, List<DataverseRow> rows, Func<DataverseRow, (string Name, string Value)> key, CancellationToken ct)
    {
        var targets = rows.Select(r =>
        {
            var (name, value) = key(r);
            var o = new Dictionary<string, object?> { ["@odata.type"] = $"Microsoft.Dynamics.CRM.{Prefix}{table}", [name] = value };
            foreach (var (column, v) in r.Values) o[Prefix + column] = v;
            return o;
        });
        var body = JsonSerializer.Serialize(new { Targets = targets });
        using var answer = await SendAsync(HttpMethod.Post, $"{Prefix}{table}s/Microsoft.Dynamics.CRM.{action}", body, ct);
        if (answer.IsSuccessStatusCode) return null;
        var why = await ProblemAsync(answer, ct);
        if (answer.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed) return why;
        throw new DataverseException(why, answer.StatusCode);
    }

    private async Task<Dictionary<string, string>> IdsAsync(string table, IEnumerable<string> names, CancellationToken ct)
    {
        var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var some in names.Chunk(NamesPerLookup))
            foreach (var row in await QueryAsync($"{Prefix}{table}s?$select={Prefix}{table}id,{Prefix}name&$filter="
                         + Uri.EscapeDataString(string.Join(" or ", some.Select(n => $"{Prefix}name eq {Quote(n)}"))), ct))
                ids[Text(row, "name")] = row[$"{Prefix}{table}id"]!.ToString();
        return ids;
    }

    // ---------- reading the handhelds' work ----------

    public async Task<IReadOnlyList<Submission>> WaitingAsync(CancellationToken ct) =>
        (await QueryAsync("hsmo_binsubmissions?$select=hsmo_binsubmissionid,hsmo_name,_createdby_value,hsmo_company,hsmo_countnumber,hsmo_binid,hsmo_location,"
            + "hsmo_claimid,hsmo_isempty,hsmo_linecount,hsmo_deviceid&$filter=" + Uri.EscapeDataString("hsmo_sendstate eq 'Waiting'") + "&$orderby=createdon", ct))
        .Select(r => new Submission(Guid.Parse(r["hsmo_binsubmissionid"]!.ToString()), Text(r, "name"), Guid.TryParse(r["_createdby_value"]?.ToString(), out var by) ? by : Guid.Empty,
            Text(r, "company").ToUpperInvariant(), Text(r, "countnumber"), Text(r, "binid"), Text(r, "location"), Text(r, "claimid"), Yes(r, "isempty"),
            Number(r, "linecount") is { } n ? (int)n : null, Text(r, "deviceid"))).ToList();

    public async Task<IReadOnlyList<CountLine>> LinesAsync(string submissionId, Guid createdBy, CancellationToken ct) =>
        (await QueryAsync("hsmo_countlines?$select=hsmo_itemnumber,hsmo_configid,hsmo_sizeid,hsmo_colorid,hsmo_styleid,hsmo_batchid,hsmo_serialid,hsmo_location,"
            + "hsmo_quantity,hsmo_unitid,hsmo_countedat,hsmo_removed&$filter="
            + Uri.EscapeDataString($"hsmo_submissionid eq {Quote(submissionId)} and _createdby_value eq {createdBy:D}") + "&$orderby=hsmo_countedat,hsmo_name", ct))
        .Where(r => !Yes(r, "removed"))
        .Select(r => new CountLine
        {
            ItemId = Text(r, "itemnumber"), ConfigId = Text(r, "configid"), InventSizeId = Text(r, "sizeid"), InventColorId = Text(r, "colorid"),
            InventStyleId = Text(r, "styleid"), InventBatchId = Text(r, "batchid"), InventSerialId = Text(r, "serialid"), WMSLocationId = Text(r, "location"),
            // No quantity is not 0: -1 makes the count service refuse the line.
            Quantity = Number(r, "quantity") ?? -1, UnitId = Text(r, "unitid"),
            CountedAt = DateTimeOffset.TryParse(Text(r, "countedat"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null,
        }).ToList();

    public async Task<string> AccountAsync(Guid userId, CancellationToken ct) =>
        (await QueryAsync("systemusers?$select=domainname&$filter=" + Uri.EscapeDataString($"systemuserid eq {userId:D}"), ct))
        .FirstOrDefault()?["domainname"]?.ToString().Trim() ?? "";

    public async Task AnswerAsync(Guid submission, bool posted, string errorCode, string message, DateTimeOffset at, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["hsmo_sendstate"] = posted ? "Posted" : "Failed", ["hsmo_errorcode"] = errorCode.Length == 0 ? null : errorCode,
            ["hsmo_answertext"] = message.Length == 0 ? null : message, ["hsmo_answeredat"] = DataverseRows.Time(at),
        });
        using var answer = await SendAsync(HttpMethod.Patch, $"hsmo_binsubmissions({submission:D})", body, ct, updateOnly: true);
        if (!answer.IsSuccessStatusCode) throw new DataverseException(await ProblemAsync(answer, ct), answer.StatusCode);
    }

    // ---------- the Web API ----------

    private async Task<List<JsonObject>> QueryAsync(string path, CancellationToken ct)
    {
        var rows = new List<JsonObject>();
        for (string? next = path; next is not null;)
        {
            using var answer = await SendAsync(HttpMethod.Get, next, null, ct);
            if (!answer.IsSuccessStatusCode) throw new DataverseException(await ProblemAsync(answer, ct), answer.StatusCode);
            var page = JsonNode.Parse(await answer.Content.ReadAsStringAsync(ct)) as JsonObject;
            rows.AddRange((page?["value"] as JsonArray ?? []).OfType<JsonObject>());
            next = page?["@odata.nextLink"]?.ToString();
        }
        return rows;
    }

    /// <summary>Sends, waiting as long as Dataverse asks (Retry-After) when it is busy.</summary>
    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? body, CancellationToken ct, bool updateOnly = false)
    {
        var url = new Uri(new Uri(environment, "/api/data/v9.2/"), path);
        // The token goes to the environment only, whatever a next link says.
        if (url.Host != environment.Host || url.Scheme != Uri.UriSchemeHttps) throw new DataverseException("Dataverse answered a link to another address.");
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, url);
            HttpResponseMessage answer;
            try
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", (await credential.GetTokenAsync(_scope, ct)).Token);
                request.Headers.Add("OData-MaxVersion", "4.0");
                request.Headers.Add("OData-Version", "4.0");
                request.Headers.Accept.ParseAdd("application/json");
                if (updateOnly) request.Headers.TryAddWithoutValidation("If-Match", "*");
                if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                answer = await http.SendAsync(request, ct);
            }
            catch (Exception e) when (e is HttpRequestException or AuthenticationFailedException || e is OperationCanceledException && !ct.IsCancellationRequested)
            {
                throw new DataverseException("Dataverse was not reached: " + e.Message);
            }
            if (answer.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout)) return answer;
            var pause = answer.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(1 << attempt);
            var status = answer.StatusCode;
            answer.Dispose();
            if (attempt == Tries || pause > LongestWait) throw new DataverseException($"Dataverse is busy ({(int)status}); asked to wait {pause.TotalSeconds:0} s.", status);
            await _wait(pause, ct);
        }
    }

    private static async Task<string> ProblemAsync(HttpResponseMessage answer, CancellationToken ct)
    {
        var text = await answer.Content.ReadAsStringAsync(ct);
        try { text = (JsonNode.Parse(text) as JsonObject)?["error"]?["message"]?.ToString() ?? text; }
        catch (JsonException) { /* not JSON: as it is */ }
        return $"{(int)answer.StatusCode} {DataverseRows.Cut(text, 500)}";
    }

    private static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
    private static string Text(JsonObject row, string column) => row[Prefix + column]?.ToString().Trim() ?? "";
    private static bool Yes(JsonObject row, string column) => Text(row, column) is "true" or "True";
    private static decimal? Number(JsonObject row, string column) =>
        decimal.TryParse(Text(row, column), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : null;
}
