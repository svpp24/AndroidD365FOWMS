// Dataverse to middleware: the bins the Power Apps handhelds closed, handed to the same CountService call as the Android
// handheld's submitBin, and the answer written back on the submission. Nothing is deleted.
using HsMobileOps.TokenFunction.Counting;
using HsMobileOps.TokenFunction.Users;
using Microsoft.Extensions.Logging;

namespace HsMobileOps.TokenFunction.Dataverse;

public sealed class DataverseUp(IDataverse dataverse, CountService counts, ILogger logger, Func<DateTimeOffset>? clock = null)
{
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);

    /// <summary>Answers every waiting submission whose lines are all there; how many it answered.</summary>
    public async Task<int> RunAsync(Dictionary<string, List<HubUser>> linked, Func<bool> more, CancellationToken ct)
    {
        var accounts = new Dictionary<Guid, string>();
        var (answered, incomplete) = (0, 0);
        foreach (var s in await dataverse.WaitingAsync(ct))
        {
            if (!more()) break;
            try
            {
                if (!accounts.TryGetValue(s.CreatedBy, out var account)) accounts[s.CreatedBy] = account = await dataverse.AccountAsync(s.CreatedBy, ct);
                if (await SubmitAsync(s, linked.GetValueOrDefault(account), ct) is not { } r) { incomplete++; continue; }
                await dataverse.AnswerAsync(s.Id, r.Success, r.ErrorCode, r.Message, _clock(), ct);
                answered++;
            }
            // Not answered: it stays Waiting and is tried again. Its ID makes a bin that was already taken harmless.
            catch (Exception e) when (e is not (OperationCanceledException or DataverseException))
            {
                logger.LogWarning("dataverse submission {Id} not handled: {Error}", s.SubmissionId, e.Message);
            }
        }
        if (answered + incomplete > 0) logger.LogInformation("dataverse: {Answered} bin(s) answered, {Incomplete} waiting for their lines", answered, incomplete);
        return answered;
    }

    /// <summary>The count service's answer, or null while lines are still on their way.</summary>
    private async Task<CountResult?> SubmitAsync(Submission s, List<HubUser>? users, CancellationToken ct)
    {
        // Who counted is who made the row, never a value in it: their user in the count's company.
        var user = users?.FirstOrDefault(u => u.Company.Equals(s.Company, StringComparison.OrdinalIgnoreCase));
        if (user is null) return CountResult.No("NOT_LINKED", "Your Microsoft account is not linked to an Inventory hub user. Ask your administrator, then send it again.");
        if (!LinkedAccounts.MayCount(user)) return CountResult.No("INACTIVE", "Your Inventory hub user is deactivated or may not use handhelds. Ask your administrator, then send it again.");
        var store = CountService.StoreOf(s.CountNumber);
        if (store.Length > 0 && !user.Warehouses.Contains(store, StringComparer.OrdinalIgnoreCase))
            return CountResult.No("NO_STORE", $"Store {store} is not one of your stores. Ask your administrator, then send it again.");
        if (s.LineCount is not { } expected) return CountResult.No("INVALID_REQUEST", "The number of lines is missing.");

        var lines = await dataverse.LinesAsync(s.SubmissionId, s.CreatedBy, ct);
        if (lines.Count != expected) return null;
        var who = new Actor(user.UserId, "Power Apps" + (s.DeviceId.Length > 0 ? " " + s.DeviceId : ""));
        var result = await counts.SubmitBinAsync(s.Company, s.CountNumber, s.BinId, s.SubmissionId, s.IsEmpty, lines, s.DeviceId, who, ct, s.ClaimId, s.Location);
        return await counts.InItsWordsAsync(s.Company, s.CountNumber, result, ct);
    }
}
