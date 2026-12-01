// /api/backup-admin/* - function-key only (AuthorizationLevel.Function): the Azure admin's restore path,
// used by restore.ps1, which reads the key with az and never prints it. Not in the portal on purpose:
// a restore must work when the portal's own users table is the one being restored.
//   GET  backups         finished backups (newest first) with their row counts, and the days kept
//   POST run             take a backup now
//   POST restore-table   {"date":"2026-12-01","table":"HsmoUsers","mode":"merge"|"replace"}
//   POST restore-files   {"date":"2026-12-01","overwrite":false}   the hsmo-hub files
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HsMobileOps.TokenFunction.Backup;

public static class BackupAdmin
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static async Task<(int Status, JsonNode Body)> HandleAsync(BackupService backup, string method, string action, string body, CancellationToken ct)
    {
        try
        {
            JsonObject Input() => (string.IsNullOrWhiteSpace(body) ? new JsonObject() : JsonNode.Parse(body) as JsonObject)
                                  ?? throw new BackupException("INVALID_REQUEST", "The body must be a JSON object.");
            string Str(JsonObject o, string name) => o[name]?.GetValue<string>() ?? "";
            switch (method.ToUpperInvariant(), action.Trim('/').ToLowerInvariant())
            {
                case ("GET", "backups"):
                {
                    var list = new JsonArray();
                    foreach (var d in (await backup.DatesAsync(ct)).Reverse())
                        list.Add(JsonSerializer.SerializeToNode(await backup.ManifestAsync(d, ct), Json));
                    return (200, new JsonObject { ["success"] = true, ["keepDays"] = backup.KeepDays, ["backups"] = list });
                }
                case ("POST", "run"):
                    return (200, Ok(JsonSerializer.SerializeToNode(await backup.RunAsync(ct), Json)));
                case ("POST", "restore-table"):
                {
                    var i = Input();
                    var r = await backup.RestoreTableAsync(Str(i, "date"), Str(i, "table"), i["mode"] is null ? "merge" : Str(i, "mode"), ct);
                    return (200, Ok(JsonSerializer.SerializeToNode(r, Json)));
                }
                case ("POST", "restore-files"):
                {
                    var i = Input();
                    var n = await backup.RestoreHubFilesAsync(Str(i, "date"), i["overwrite"]?.GetValue<bool>() == true, ct);
                    return (200, Ok(new JsonObject { ["restored"] = n }));
                }
                default:
                    return (404, Fail("NOT_FOUND", "Unknown backup action."));
            }
        }
        catch (BackupException e)
        {
            return (400, Fail(e.Code, e.Message));
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            return (400, Fail("INVALID_REQUEST", e.Message));
        }
    }

    private static JsonObject Ok(JsonNode? result) => new() { ["success"] = true, ["result"] = result };
    private static JsonObject Fail(string code, string message) => new() { ["success"] = false, ["errorCode"] = code, ["message"] = message };
}
