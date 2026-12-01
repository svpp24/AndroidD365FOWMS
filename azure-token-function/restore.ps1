<#
.SYNOPSIS
  Lists the middleware's backups, takes one now, or restores one table or the hub files from a backup
  (docs/middleware-spec.md, "If the middleware breaks").

.DESCRIPTION
  Run by the customer's Azure admin, signed in with `az login` to the tenant and subscription of the
  middleware. Calls the Function App's /api/backup-admin with its function key, which this script reads
  with az and never prints.

  A restore first saves the table as it is now (restores/<time>/<table>.jsonl.gz in the backup
  container, same format as the nightly files), in case the restore was the wrong one.
    -Mode merge    every row in the backup is written back as it was; rows made since stay (default)
    -Mode replace  the table becomes exactly the backup; rows made since are deleted

  Tables: HsmoUsers, HsmoUserSignIn, HsmoDevices, HsmoSetupCodes, HsmoMenus, HsmoModuleSwitches,
  HsmoFeedback, HsmoSignInLog, HsmoDeviceWork, HsmoWorkerSessions, HsmoDeviceCheckIns, HsmoPushTokens,
  HsmoCounts, HsmoCountNumbers, HsmoCountBins, HsmoBinLines, HsmoCountLog (and any later Hsmo* table).

.EXAMPLE
  ./restore.ps1 -Name func-contoso-mobileops-token-prod-weu -ResourceGroup rg-contoso-mobileops-prod-weu -List
.EXAMPLE
  ./restore.ps1 -Name func-contoso-mobileops-token-prod-weu -ResourceGroup rg-contoso-mobileops-prod-weu -Date 2026-12-01 -Table HsmoUsers
.EXAMPLE
  ./restore.ps1 -Name func-contoso-mobileops-token-prod-weu -ResourceGroup rg-contoso-mobileops-prod-weu -Date 2026-12-01 -HubFiles
#>
[CmdletBinding(DefaultParameterSetName = 'List')]
param(
    [Parameter(Mandatory)] [string] $Name,
    [string] $ResourceGroup = "$Name-rg",
    [Parameter(ParameterSetName = 'List')] [switch] $List,
    [Parameter(ParameterSetName = 'Run', Mandatory)] [switch] $Run,
    [Parameter(ParameterSetName = 'Table', Mandatory)] [Parameter(ParameterSetName = 'Files', Mandatory)] [ValidatePattern('^\d{4}-\d{2}-\d{2}$')] [string] $Date,
    [Parameter(ParameterSetName = 'Table', Mandatory)] [ValidatePattern('^Hsmo[A-Za-z0-9]+$')] [string] $Table,
    [Parameter(ParameterSetName = 'Table')] [ValidateSet('merge', 'replace')] [string] $Mode = 'merge',
    [Parameter(ParameterSetName = 'Files', Mandatory)] [switch] $HubFiles,
    [Parameter(ParameterSetName = 'Files')] [switch] $Overwrite,
    # No question before a restore (for scripts).
    [switch] $Force
)
$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$hostName = & az functionapp show -n $Name -g $ResourceGroup --query "defaultHostName || properties.defaultHostName" -o tsv
if ($LASTEXITCODE -ne 0 -or -not $hostName) { throw "Function App $Name not found in $ResourceGroup (az login to the right subscription?)." }
$key = & az functionapp keys list -n $Name -g $ResourceGroup --query functionKeys.default -o tsv 2>$null
if ($LASTEXITCODE -ne 0 -or -not $key) { throw "Could not read the Function App's default function key (needs Contributor on $Name)." }
$base = "https://$hostName/api/backup-admin"

function Call([string] $method, [string] $action, $body) {
    $args2 = @{ Method = $method; Uri = "$base/$action"; Headers = @{ 'x-functions-key' = $key }; TimeoutSec = 600 }
    if ($body) { $args2.Body = ($body | ConvertTo-Json -Compress); $args2.ContentType = 'application/json' }
    try { return Invoke-RestMethod @args2 }
    catch {
        $detail = $_.ErrorDetails.Message
        if ($detail) { try { $j = $detail | ConvertFrom-Json; throw "$($j.errorCode): $($j.message)" } catch [System.ArgumentException] { } }
        throw "The middleware answered: $($_.Exception.Message) $detail"
    }
}

switch ($PSCmdlet.ParameterSetName) {
    'List' {
        $a = Call GET backups $null
        Write-Host "Finished backups (kept $($a.keepDays) days), newest first:"
        foreach ($b in $a.backups) {
            $rows = ($b.tables.PSObject.Properties | Measure-Object -Property Value -Sum).Sum
            Write-Host ("  {0}  {1,3} tables  {2,8} rows  {3,5} hub files  ({4:HH:mm} UTC)" -f $b.date, @($b.tables.PSObject.Properties).Count, $rows, $b.files, ([DateTimeOffset]$b.finishedUtc).UtcDateTime)
        }
        if (-not $a.backups) { Write-Host '  none yet - take one with -Run' -ForegroundColor Yellow }
    }
    'Run' {
        $r = (Call POST run $null).result
        Write-Host "Backup $($r.date) taken: $(@($r.tables.PSObject.Properties).Count) tables, $($r.files) hub files ($($r.newFiles) new)." -ForegroundColor Green
    }
    'Table' {
        $b = (Call GET backups $null).backups | Where-Object { $_.date -eq $Date }
        if (-not $b) { throw "No finished backup for $Date. -List shows the dates." }
        $rows = $b.tables.$Table
        if ($null -eq $rows) { throw "The $Date backup has no table $Table." }
        $what = if ($Mode -eq 'replace') { "REPLACE $Table with the $Date backup ($rows rows); rows made since are deleted" } else { "write the $Date backup's $rows rows back into $Table; rows made since stay" }
        if (-not $Force) {
            Write-Host "This will $what. The table as it is now is saved first." -ForegroundColor Yellow
            if ((Read-Host "Type the table name to go ahead") -cne $Table) { Write-Host 'Nothing done.'; return }
        }
        $r = (Call POST restore-table @{ date = $Date; table = $Table; mode = $Mode }).result
        Write-Host "$Table restored from $Date ($Mode): $($r.restored) rows written, $($r.removed) removed. The table before: $($r.safetyCopy) in the backup container." -ForegroundColor Green
    }
    'Files' {
        if (-not $Force) {
            $how = if ($Overwrite) { 'put back every hub file listed in the backup, overwriting newer copies' } else { 'put back the hub files listed in the backup that are missing now' }
            Write-Host "This will $how ($Date)." -ForegroundColor Yellow
            if ((Read-Host "Type yes to go ahead") -ne 'yes') { Write-Host 'Nothing done.'; return }
        }
        $r = (Call POST restore-files @{ date = $Date; overwrite = [bool]$Overwrite }).result
        Write-Host "$($r.restored) hub file(s) restored from $Date." -ForegroundColor Green
    }
}
