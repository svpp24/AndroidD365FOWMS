// Known log events the Azure Monitor alerts match (setup.ps1, docs/middleware-spec.md "If the middleware
// breaks"). Each is logged at Warning or above - the worker's Application Insights keeps Warning and up
// by default - with the event name first, so an alert is: traces | where message startswith '<event>'.
// Keep the names: the alerts in the customer's tenant match these strings.
namespace HsMobileOps.TokenFunction;

public static class AlertEvents
{
    /// <summary>A call to D365FO failed to connect or D365FO answered an error (5xx, 401/403).</summary>
    public const string D365Unreachable = "HSMO_D365_UNREACHABLE";
    /// <summary>A posting to D365FO failed (journal not written, journal not posted; the postings outbox too).</summary>
    public const string PostingFailed = "HSMO_POSTING_FAILED";
    /// <summary>The daily backup did not finish.</summary>
    public const string BackupFailed = "HSMO_BACKUP_FAILED";
    /// <summary>The daily backup finished (an alert fires when none is seen for 26 hours).</summary>
    public const string BackupOk = "HSMO_BACKUP_OK";
    /// <summary>A table or the hub files were restored from a backup.</summary>
    public const string Restore = "HSMO_RESTORE";
}
