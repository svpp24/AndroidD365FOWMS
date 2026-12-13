<#
.SYNOPSIS
  Sets up the Mobile Ops token service in the customer's own Azure tenant (docs/device-setup.md).

.DESCRIPTION
  Run by the customer's Azure admin, signed in with `az login` to the right tenant and subscription.
  Creates: a resource group, a storage account, a C# (.NET 10 isolated) Function App on the Flex
  Consumption plan - inside the monthly free grant for a fleet of handhelds - with a managed identity, and
  1-10 app registrations for D365FO. No secrets: each app registration trusts the Function App's
  managed identity (a federated credential), so there is nothing to store, leak or renew. Then
  deploys this folder's code.

  Afterwards, in D365FO:
    1. System administration > Setup > Microsoft Entra applications: add each client ID printed
       at the end, with the user the handhelds' integration already uses.
  Then, in the Inventory hub portal (<url>/api/portal), make device setup codes; handhelds scan them.

  Re-running is safe: existing resources are kept; -AppCount above the current number adds
  registrations. -RemoveSecrets deletes client secrets an older version of this script made.

  Free-grant settings: on-demand only (no always-ready instances - those are billed), 512 MB
  instances, at most -MaxInstances instances. Each session request costs about 0.1 GB-s; 100
  handhelds use about 7,000 GB-s and 75,000 executions a month of the 100,000 GB-s and 250,000
  executions free per subscription. The storage account costs cents a month.

  The code: token-function.zip next to this script (built with publish.ps1), else it publishes
  TokenFunction with the .NET 10 SDK.

  Optional, push notifications (new counts, recounts) - Firebase Cloud Messaging, no key anywhere:
  -FirebaseProjectId, -FirebaseProjectNumber and -FirebaseAndroidApps
  ("com.d365fo.mobileops=<app id>;com.d365fo.mobileops.debug=<app id>") from the Firebase project,
  and -FirebaseApiKey (the project's Android API key, not secret). The Function App's identity signs
  in to Google through workload identity federation: with gcloud installed and signed in to Google,
  this script makes the pool, provider and the fcm-sender service account; otherwise it prints the
  gcloud commands for the Google admin.

  Optional, hazard counts from an outside system: -HazardClients (the calling apps' client IDs) and
  -HazardAudience (the token audience those apps ask for, e.g. this middleware's app ID URI).

  Security (portal hardening, 13 Dec 2026):
  - No storage keys: the Function App reaches its storage account, and takes its deployments, with its
    managed identity; the AzureWebJobsStorage and DEPLOYMENT_STORAGE_CONNECTION_STRING connection
    strings are removed.
  - Secrets in Key Vault: SESSION_KEY (and FCM_API_KEY when given) live in the Key Vault kv<name> and the
    app settings only point at them (@Microsoft.KeyVault references).
  Both need role assignments, so an Owner (or User Access Administrator) runs this; with less, the
  script warns and leaves those settings as they are.
  - Kudu (the SCM deploy site): -DeployIps limits it to those addresses (CIDR, e.g. 203.0.113.10/32).
    The app and portal stay open to all, as handhelds work over mobile data. Later re-runs must come
    from one of those addresses (or list the new one in -DeployIps).

  Storage: the item sync cache (hsmo-sku) and the hub's files (hsmo-hub) are blob containers the
  code makes itself in the Function App's storage account; tables likewise. Blob soft delete (14 days),
  container soft delete and versioning are turned on; old versions go after 14 days (item sync files
  after 1 day) so versions don't pile up.

  Backups (docs/middleware-spec.md, "If the middleware breaks"): the middleware copies its tables and
  hub files every night at 02:10 UTC to the hsmo-backup container, kept -BackupKeepDays (default 35).
  -BackupStorage Separate (default) puts that container in its own storage account in its own resource
  group (<ResourceGroup>-backup, with a delete lock), so deleting or breaking the app's resource group
  leaves the backups; SeparateGrs makes that account geo-redundant (a copy in the paired region, about
  twice the storage price - still cents for this data); Same keeps it in the app's account.
  Restore with restore.ps1.

  Monitoring: a Log Analytics workspace (<name>-logs, 30 days, -LogsDailyCapGb a day) and a
  workspace-based Application Insights (<name>) connected to the Function App. With -AlertEmail, Azure
  Monitor alerts mail that address: HTTP 5xx above 5 %, the middleware not answering (availability test
  on /api/portal/: -AvailabilityTest Basic, 1 region every 15 minutes, about $3 a month; Full, 3 regions
  every 5 minutes, about $25 a month), D365FO unreachable, postings failing, the backup
  failing or missing for 26 hours. Nothing secret is printed.

  Global admin: the portal's user ID admin, with no user record - portal admin in every company. On the
  first run (or with -SetPortalAdminPassword) this asks for its password twice, hidden, and stores only
  its hash (set-portal-admin.ps1, which can also be run on its own later).

.EXAMPLE
  ./setup.ps1 -Name func-contoso-mobileops-token-prod-weu -ResourceGroup rg-contoso-mobileops-prod-weu -Location westeurope -D365Urls https://contoso.operations.dynamics.com -AppCount 3 -AlertEmail it-alerts@contoso.com -BackupStorage SeparateGrs
#>
param(
    [Parameter(Mandatory)] [ValidatePattern('^[a-z0-9-]{3,40}$')] [string] $Name,
    [Parameter(Mandatory)] [string] $Location,
    [Parameter(Mandatory)] [string[]] $D365Urls,
    [ValidateRange(1, 10)] [int] $AppCount = 2,
    [string] $ResourceGroup = "$Name-rg",
    [ValidateRange(1, 100)] [int] $MaxInstances = 10,
    [switch] $RemoveSecrets,
    [string] $FirebaseProjectId,
    [string] $FirebaseProjectNumber,
    [string] $FirebaseAndroidApps,
    [string] $FirebaseApiKey,
    [string[]] $HazardClients,
    [string] $HazardAudience,
    [ValidateSet('Separate', 'SeparateGrs', 'Same')] [string] $BackupStorage = 'Separate',
    [ValidateRange(1, 3650)] [int] $BackupKeepDays = 35,
    [string] $AlertEmail,
    [ValidateRange(0.1, 100)] [double] $LogsDailyCapGb = 1,
    [ValidateSet('Basic', 'Full')] [string] $AvailabilityTest = 'Basic',
    [switch] $SetPortalAdminPassword,
    [string[]] $DeployIps
)
$ErrorActionPreference = 'Stop'
# The az CLI itself: a function named Az would otherwise call itself (PowerShell names ignore case).
$azCli = (Get-Command az -CommandType Application | Select-Object -First 1).Source
function Az { $ErrorActionPreference = 'Continue'; $out = & $azCli @args; if ($LASTEXITCODE -ne 0) { throw "az $($args[0..3] -join ' ') failed (arguments not shown)" }; $out }
function Exists { $ErrorActionPreference = 'Continue'; & $azCli @args -o none 2>$null; return ($LASTEXITCODE -eq 0) }
# Exists and SetSettings: Windows PowerShell turns a native command's redirected stderr into an error under 'Stop'.
# App settings: the values never reach the screen, not even in an error.
function SetSettings {
    # Through a JSON file: values with ; = or quotes survive az.cmd, and never appear on a command line or the screen.
    $ErrorActionPreference = 'Continue'
    $map = [ordered]@{}; foreach ($a in $args) { $i = $a.IndexOf('='); $map[$a.Substring(0, $i)] = $a.Substring($i + 1) }
    $file = Join-Path ([IO.Path]::GetTempPath()) ("hsmo-settings-" + [guid]::NewGuid().ToString('N') + '.json')
    [IO.File]::WriteAllText($file, ($map | ConvertTo-Json -Compress), (New-Object Text.UTF8Encoding $false))
    try { & $azCli functionapp config appsettings set -n $Name -g $ResourceGroup -o none --settings "@$file" 2>$null }
    finally { Remove-Item $file -ErrorAction SilentlyContinue }
    if ($LASTEXITCODE -ne 0) { throw "Setting $($map.Keys -join ', ') failed (values not shown)." }
}
# Monitoring pieces: a failure is reported and the rest carries on (they can be made in the Azure portal).
function TryAz { & $azCli @args -o none; if ($LASTEXITCODE -ne 0) { Write-Warning "Not made: az $($args[0..3] -join ' ') $($args[[array]::IndexOf($args, '-n') + 1]) - see the error above." } }
# True when the principal has the role at the scope (already, or granted now).
function Grant-Role([string] $principalId, [string] $role, [string] $scope, [string] $type = 'ServicePrincipal') {
    $ErrorActionPreference = 'Continue'
    $has = & $azCli role assignment list --scope $scope --fill-principal-name false -o tsv `
        --query "[?principalId=='$principalId' && roleDefinitionName=='$role'] | length(@)" 2>$null
    if ($LASTEXITCODE -eq 0 -and $has -ne '0') { return $true }
    & $azCli role assignment create --assignee-object-id $principalId --assignee-principal-type $type `
        --role $role --scope $scope -o none 2>$null
    return ($LASTEXITCODE -eq 0)
}
function Grant-BackupAccess([string] $principalId, [string] $scope) { Grant-Role $principalId 'Storage Blob Data Contributor' $scope }
foreach ($ip in $DeployIps) { if ($ip -notmatch '^\d{1,3}(\.\d{1,3}){3}(/\d{1,2})?$') { throw "-DeployIps: $ip is not an IPv4 address or CIDR range." } }
if ($AlertEmail -and $AlertEmail -notmatch '^[^@\s]+@[^@\s]+\.[^@\s]+$') { throw "-AlertEmail is not an email address." }

$tenant = Az account show --query tenantId -o tsv
$subscription = Az account show --query id -o tsv
Write-Host "Tenant $tenant, subscription $subscription"
foreach ($u in $D365Urls) { if ($u -notmatch '^https://') { throw "D365FO URL must start with https://: $u" } }

# Storage account names: 3-24 lower-case letters and digits ("st" + the name without "func-").
$plain = ($Name -replace '^func-', '') -replace '-', ''
$storage = ('st' + $plain).Substring(0, [Math]::Min(24, $plain.Length + 2))

Az group create -n $ResourceGroup -l $Location -o none
if (-not (Exists storage account show -n $storage -g $ResourceGroup)) {
    Az storage account create -n $storage -g $ResourceGroup -l $Location --sku Standard_LRS --min-tls-version TLS1_2 --allow-blob-public-access false -o none
}
# A deleted or overwritten blob (hub files, item sync) can be brought back for 14 days. Tables have no
# soft delete in Azure: the nightly backup covers them.
Az storage account blob-service-properties update -n $storage -g $ResourceGroup --enable-delete-retention true --delete-retention-days 14 `
    --enable-container-delete-retention true --container-delete-retention-days 14 --enable-versioning true -o none
$lifecycle = @{ rules = @(
    @{ enabled = $true; name = 'old-versions'; type = 'Lifecycle'; definition = @{
        actions = @{ version = @{ delete = @{ daysAfterCreationGreaterThan = 14 } } }; filters = @{ blobTypes = @('blockBlob') } } },
    @{ enabled = $true; name = 'item-sync-versions'; type = 'Lifecycle'; definition = @{
        actions = @{ version = @{ delete = @{ daysAfterCreationGreaterThan = 1 } } }; filters = @{ blobTypes = @('blockBlob'); prefixMatch = @('hsmo-sku/') } } }
) } | ConvertTo-Json -Depth 10 -Compress
$lifecycleFile = Join-Path ([IO.Path]::GetTempPath()) "$Name-lifecycle.json"
Set-Content -Path $lifecycleFile -Value $lifecycle -Encoding ascii
Az storage account management-policy create --account-name $storage -g $ResourceGroup --policy "@$lifecycleFile" -o none
Remove-Item $lifecycleFile -ErrorAction SilentlyContinue
if (-not (Exists functionapp show -n $Name -g $ResourceGroup)) {
    Az functionapp create -n $Name -g $ResourceGroup --storage-account $storage --flexconsumption-location $Location `
        --runtime dotnet-isolated --runtime-version 10.0 --instance-memory 512 --maximum-instance-count $MaxInstances `
        --https-only true -o none
}
$principal = Az functionapp identity assign -n $Name -g $ResourceGroup --query principalId -o tsv

# App registrations for D365FO: "<name>-d365-1" ... each trusts the Function App's identity.
$fic = @{
    name      = 'mobileops-token-function'
    issuer    = "https://login.microsoftonline.com/$tenant/v2.0"
    subject   = $principal
    audiences = @('api://AzureADTokenExchange')
    description = 'The Mobile Ops token function (its managed identity) - no client secret.'
} | ConvertTo-Json -Compress
$ficFile = Join-Path ([IO.Path]::GetTempPath()) "$Name-fic.json"
Set-Content -Path $ficFile -Value $fic -Encoding utf8
$apps = [System.Collections.Generic.List[string]]::new()
for ($i = 1; $i -le $AppCount; $i++) {
    $display = "$Name-d365-$i"
    $appId = Az ad app list --display-name $display --query '[0].appId' -o tsv
    if (-not $appId) {
        $appId = Az ad app create --display-name $display --sign-in-audience AzureADMyOrg --query appId -o tsv
        Az ad sp create --id $appId -o none
    }
    $subjects = @(Az ad app federated-credential list --id $appId --query '[].subject' -o tsv)
    if ($subjects -notcontains $principal) {
        # A recreated Function App has a new identity: replace the old trust.
        $old = Az ad app federated-credential list --id $appId --query "[?name=='mobileops-token-function'].id" -o tsv
        if ($old) { Az ad app federated-credential delete --id $appId --federated-credential-id $old -o none }
        Az ad app federated-credential create --id $appId --parameters "@$ficFile" -o none
    }
    if ($RemoveSecrets) {
        $keys = @(Az ad app credential list --id $appId --query '[].keyId' -o tsv)
        foreach ($k in $keys) { if ($k) { Az ad app credential delete --id $appId --key-id $k -o none } }
    }
    $apps.Add($appId)
}
Remove-Item $ficFile -ErrorAction SilentlyContinue
$json = ConvertTo-Json -InputObject @($apps) -Compress

SetSettings `
    "TENANT_ID=$tenant" "D365_URLS=$($D365Urls -join ',')" `
    "APP_REGISTRATIONS=$json"

# The key that signs the gateway's device sessions: made once, kept on later runs (a new key only
# means every handheld quietly asks for a new session).
$hasKey = Az functionapp config appsettings list -n $Name -g $ResourceGroup --query "[?name=='SESSION_KEY'] | length(@)" -o tsv
if ($hasKey -ne '1') {
    $bytes = New-Object byte[] 32
    [System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    SetSettings "SESSION_KEY=$([Convert]::ToBase64String($bytes))"
}

# The portal's global admin (user ID admin): its password typed by the admin running this, only the hash stored.
$hasAdmin = Az functionapp config appsettings list -n $Name -g $ResourceGroup --query "[?name=='PORTAL_ADMIN_HASH'] | length(@)" -o tsv
if ($SetPortalAdminPassword -or $hasAdmin -ne '1') {
    & (Join-Path $PSScriptRoot 'set-portal-admin.ps1') -Name $Name -ResourceGroup $ResourceGroup
}

# Push notifications (optional): FCM with the Function App's identity - no Google key anywhere.
if ($FirebaseProjectId) {
    if (-not $FirebaseProjectNumber -or -not $FirebaseAndroidApps) { throw '-FirebaseProjectId needs -FirebaseProjectNumber and -FirebaseAndroidApps too.' }
    $pool = 'inventory-hub-azure'; $providerId = 'middleware'; $sa = "fcm-sender@$FirebaseProjectId.iam.gserviceaccount.com"
    $provider = "//iam.googleapis.com/projects/$FirebaseProjectNumber/locations/global/workloadIdentityPools/$pool/providers/$providerId"
    $exchangeApp = 'fb60f99c-7a34-4190-8149-302f77469936' # the audience of Azure managed identity tokens for api://AzureADTokenExchange
    $google = @(
        "gcloud services enable iamcredentials.googleapis.com sts.googleapis.com fcm.googleapis.com --project $FirebaseProjectId",
        "gcloud iam service-accounts create fcm-sender --display-name=`"Inventory hub push sender`" --project $FirebaseProjectId",
        "gcloud projects add-iam-policy-binding $FirebaseProjectId --member=serviceAccount:$sa --role=roles/firebasecloudmessaging.admin --condition=None",
        "gcloud iam workload-identity-pools create $pool --location=global --display-name=`"Inventory hub middleware`" --project $FirebaseProjectId",
        "gcloud iam workload-identity-pools providers create-oidc $providerId --location=global --workload-identity-pool=$pool --issuer-uri=https://login.microsoftonline.com/$tenant/v2.0 --allowed-audiences=$exchangeApp --attribute-mapping=google.subject=assertion.sub --attribute-condition=`"assertion.sub=='$principal'`" --project $FirebaseProjectId",
        "gcloud iam service-accounts add-iam-policy-binding $sa --role=roles/iam.workloadIdentityUser --member=principal://iam.googleapis.com/projects/$FirebaseProjectNumber/locations/global/workloadIdentityPools/$pool/subject/$principal --project $FirebaseProjectId"
    )
    if (Get-Command gcloud -ErrorAction SilentlyContinue) {
        # Each step may already exist from an earlier run: carry on.
        foreach ($c in $google) { Write-Host "> $c"; Invoke-Expression "$c 2>&1" | Out-Null }
    } else {
        Write-Host "gcloud is not installed here. The Google admin runs these (Cloud Shell works):" -ForegroundColor Yellow
        $google | ForEach-Object { Write-Host "  $_" }
    }
    $push = @("FCM_PROJECT_ID=$FirebaseProjectId", "FCM_WIF_PROVIDER=$provider", "FCM_SERVICE_ACCOUNT_EMAIL=$sa", "FCM_ANDROID_APPS=$FirebaseAndroidApps")
    if ($FirebaseApiKey) { $push += "FCM_API_KEY=$FirebaseApiKey" } else { Write-Host 'No -FirebaseApiKey: push stays off until FCM_API_KEY is set.' -ForegroundColor Yellow }
    SetSettings @push
}

# Hazard counts from an outside system (optional).
if ($HazardClients) {
    if (-not $HazardAudience) { throw '-HazardClients needs -HazardAudience too.' }
    SetSettings "HAZARD_API_CLIENTS=$($HazardClients -join ',')" "HAZARD_API_AUDIENCE=$HazardAudience"
}

# No storage keys (13 Dec 2026): the identity reaches the app's storage account (blobs, queues, tables)
# and takes deployments from it; then the connection strings go.
$storageId = Az storage account show -n $storage -g $ResourceGroup --query id -o tsv
$storageRoles = @('Storage Blob Data Owner', 'Storage Queue Data Contributor', 'Storage Table Data Contributor')
if (@($storageRoles | Where-Object { -not (Grant-Role $principal $_ $storageId) }).Count -eq 0) {
    SetSettings "AzureWebJobsStorage__accountName=$storage"
    Az functionapp deployment config set -n $Name -g $ResourceGroup --deployment-storage-auth-type SystemAssignedIdentity -o none
    [void](Exists functionapp config appsettings delete -n $Name -g $ResourceGroup --setting-names AzureWebJobsStorage DEPLOYMENT_STORAGE_CONNECTION_STRING)
    Write-Host "Storage: reached with the Function App's identity; no connection strings." 
} else {
    Write-Warning "Could not give the Function App's identity the storage roles (needs Owner or User Access Administrator). The storage connection strings stay until an Owner re-runs this script."
}

# Secrets in Key Vault (13 Dec 2026): the values move into kv<name>; the app settings point at them.
$vault = ('kv' + $plain).Substring(0, [Math]::Min(24, $plain.Length + 2))
if (-not (Exists keyvault show -n $vault -g $ResourceGroup)) {
    Az keyvault create -n $vault -g $ResourceGroup -l $Location --enable-rbac-authorization true --retention-days 90 -o none
}
$vaultId = Az keyvault show -n $vault -g $ResourceGroup --query id -o tsv
$me = & $azCli ad signed-in-user show --query id -o tsv 2>$null
$canWrite = $me -and (Grant-Role $me 'Key Vault Secrets Officer' $vaultId 'User')
$canRead = Grant-Role $principal 'Key Vault Secrets User' $vaultId
if ($canWrite -and $canRead) {
    foreach ($sec in @(@{ Setting = 'SESSION_KEY'; Secret = 'session-key' }, @{ Setting = 'FCM_API_KEY'; Secret = 'fcm-api-key' })) {
        $value = Az functionapp config appsettings list -n $Name -g $ResourceGroup --query "[?name=='$($sec.Setting)'].value | [0]" -o tsv
        if (-not $value -or $value.StartsWith('@Microsoft.KeyVault(')) { continue }
        # Through a file: the value never appears on a command line or the screen. A new role can take a minute to apply.
        $file = Join-Path ([IO.Path]::GetTempPath()) ("hsmo-secret-" + [guid]::NewGuid().ToString('N'))
        [IO.File]::WriteAllText($file, $value, (New-Object Text.UTF8Encoding $false)); $value = $null
        try {
            $stored = $false
            for ($try = 0; $try -lt 12 -and -not $stored; $try++) {
                & $azCli keyvault secret set --vault-name $vault -n $sec.Secret --file $file --encoding utf-8 -o none 2>$null
                $stored = ($LASTEXITCODE -eq 0); if (-not $stored) { Start-Sleep -Seconds 10 }
            }
        } finally { Remove-Item $file -ErrorAction SilentlyContinue }
        if (-not $stored) { Write-Warning "$($sec.Setting) could not be put in $vault; it stays a plain app setting."; continue }
        SetSettings "$($sec.Setting)=@Microsoft.KeyVault(VaultName=$vault;SecretName=$($sec.Secret))"
    }
    Write-Host "Secrets: SESSION_KEY$(if ($FirebaseApiKey) { ' and FCM_API_KEY' }) in Key Vault $vault."
} else {
    Write-Warning "Could not set the Key Vault roles on $vault (needs Owner or User Access Administrator). SESSION_KEY and FCM_API_KEY stay plain app settings until an Owner re-runs this script."
}

# Backups: the hsmo-backup container in a second account (own resource group, delete lock), reached
# with the Function App's identity only (no account keys), or in the app's own account (-BackupStorage Same).
if ($BackupStorage -eq 'Same') {
    [void](Exists functionapp config appsettings delete -n $Name -g $ResourceGroup --setting-names BACKUP_STORAGE)
    SetSettings "BACKUP_KEEP_DAYS=$BackupKeepDays"
    Write-Host "Backups: in $storage (the app's own account) - deleting that account loses them; -BackupStorage Separate is safer." -ForegroundColor Yellow
} else {
    $backupGroup = "$ResourceGroup-backup"
    $backupAccount = ('stbk' + $plain).Substring(0, [Math]::Min(24, $plain.Length + 4))
    $backupSku = if ($BackupStorage -eq 'SeparateGrs') { 'Standard_GRS' } else { 'Standard_LRS' }
    Az group create -n $backupGroup -l $Location -o none
    if (-not (Exists storage account show -n $backupAccount -g $backupGroup)) {
        Az storage account create -n $backupAccount -g $backupGroup -l $Location --sku $backupSku --min-tls-version TLS1_2 `
            --allow-blob-public-access false --allow-shared-key-access false -o none
    } else {
        Az storage account update -n $backupAccount -g $backupGroup --sku $backupSku -o none
    }
    Az storage account blob-service-properties update -n $backupAccount -g $backupGroup --enable-delete-retention true --delete-retention-days 14 `
        --enable-container-delete-retention true --container-delete-retention-days 14 -o none
    $backupId = Az storage account show -n $backupAccount -g $backupGroup --query id -o tsv
    # The role and the lock need Owner or User Access Administrator. Without them the backups stay in the
    # app's own account, and the commands for an Owner are printed.
    $granted = Grant-BackupAccess $principal $backupId
    if ($granted -and -not (Exists lock show -n hsmo-backup-keep -g $backupGroup --resource $backupAccount --resource-type Microsoft.Storage/storageAccounts)) {
        TryAz lock create -n hsmo-backup-keep -t CanNotDelete -g $backupGroup --resource $backupAccount --resource-type Microsoft.Storage/storageAccounts `
            --notes 'Inventory hub middleware backups. Remove this lock only to retire the middleware.'
    }
    if ($granted) {
        SetSettings "BACKUP_STORAGE=$backupAccount" "BACKUP_KEEP_DAYS=$BackupKeepDays"
    } else {
        SetSettings "BACKUP_KEEP_DAYS=$BackupKeepDays"
        Write-Warning "Could not let the Function App write to $backupAccount (needs Owner or User Access Administrator). Backups go to the app's own account until an Owner runs:"
        Write-Host "  az role assignment create --assignee-object-id $principal --assignee-principal-type ServicePrincipal --role 'Storage Blob Data Contributor' --scope $backupId"
        Write-Host "  az lock create -n hsmo-backup-keep -t CanNotDelete -g $backupGroup --resource $backupAccount --resource-type Microsoft.Storage/storageAccounts"
        Write-Host "  az functionapp config appsettings set -n $Name -g $ResourceGroup --settings BACKUP_STORAGE=$backupAccount"
    }
    if ($BackupStorage -eq 'Separate') { Write-Host "Backups: $backupAccount ($backupSku). -BackupStorage SeparateGrs keeps a copy in the paired region too." }
}

# Monitoring: a workspace-based Application Insights for the Function App (an existing one is kept;
# a classic one is moved onto the workspace).
Az extension add --name application-insights --upgrade --yes --only-show-errors
$workspace = "$Name-logs"
if (-not (Exists monitor log-analytics workspace show -g $ResourceGroup -n $workspace)) {
    Az monitor log-analytics workspace create -g $ResourceGroup -n $workspace -l $Location --retention-time 30 --quota $LogsDailyCapGb.ToString([Globalization.CultureInfo]::InvariantCulture) -o none
}
$workspaceId = Az monitor log-analytics workspace show -g $ResourceGroup -n $workspace --query id -o tsv
if (Exists monitor app-insights component show --app $Name -g $ResourceGroup) {
    $linked = Az monitor app-insights component show --app $Name -g $ResourceGroup --query workspaceResourceId -o tsv
    if (-not $linked) { Az monitor app-insights component update --app $Name -g $ResourceGroup --workspace $workspaceId -o none }
} else {
    Az monitor app-insights component create --app $Name -g $ResourceGroup -l $Location --kind web --application-type web --workspace $workspaceId -o none
}
$insightsId = Az monitor app-insights component show --app $Name -g $ResourceGroup --query id -o tsv
SetSettings "APPLICATIONINSIGHTS_CONNECTION_STRING=$(Az monitor app-insights component show --app $Name -g $ResourceGroup --query connectionString -o tsv)"

# Alerts (Azure Monitor), mailed to -AlertEmail. The log alerts match the events in TokenFunction/AlertEvents.cs.
$hostName = Az functionapp show -n $Name -g $ResourceGroup --query "defaultHostName || properties.defaultHostName" -o tsv
if ($AlertEmail) {
    Az extension add --name scheduled-query --upgrade --yes --only-show-errors
    Az monitor action-group create -g $ResourceGroup -n "$Name-alerts" --short-name hsmoalerts --action email admin $AlertEmail -o none
    $actionGroup = Az monitor action-group show -g $ResourceGroup -n "$Name-alerts" --query id -o tsv
    # The middleware answering: /api/portal/ (a static page - no storage, no D365FO). Standard tests are billed
    # per run: Basic is 1 region every 15 minutes (about 2,900 runs a month), Full 3 regions every 5 minutes (about 26,000).
    $ping = "$Name-ping"
    if ($AvailabilityTest -eq 'Full') {
        $pingEvery = 300; $pingWhere = @('--locations', 'Id=emea-nl-ams-azr', '--locations', 'Id=emea-fr-pra-edge', '--locations', 'Id=apac-sg-sin-azr')
        $down = @{ every = '5m'; window = '15m'; failed = 3; text = '3 times in 15 minutes' }
    } else {
        $pingEvery = 900; $pingWhere = @('--locations', 'Id=emea-nl-ams-azr')
        $down = @{ every = '15m'; window = '1h'; failed = 2; text = '2 times in an hour' }
    }
    TryAz monitor app-insights web-test create -g $ResourceGroup -n $ping -l $Location --web-test-kind standard --defined-web-test-name $ping `
        --synthetic-monitor-id $ping --enabled true --frequency $pingEvery --timeout 30 --retry-enabled true --http-verb GET `
        --request-url "https://$hostName/api/portal/" --expected-status-code 200 @pingWhere --tags "hidden-link:$insightsId=Resource"
    # One log alert per rule: the query returns a row when the rule is broken. (No double quotes or percent
    # signs in the queries: az is a .cmd file on Windows.)
    $rules = @(
        @{ n = 'http-5xx'; sev = 2; every = '5m'; window = '15m'; what = 'More than 5 in 100 middleware requests answered 5xx (at least 20 requests).'
           q = 'requests | where toint(resultCode) >= 100 | summarize total = count(), failed = countif(toint(resultCode) >= 500) | where total >= 20 and failed * 100.0 / total > 5' },
        @{ n = 'not-answering'; sev = 1; every = $down.every; window = $down.window; what = "The middleware did not answer the availability test ($ping) $($down.text)."
           q = "availabilityResults | where name == '$ping' | summarize failed = countif(tostring(success) in ('0', 'False', 'false')) | where failed >= $($down.failed)" },
        @{ n = 'd365-unreachable'; sev = 2; every = '5m'; window = '15m'; what = 'D365FO could not be reached (or answered errors) 3 or more times in 15 minutes.'
           q = "traces | where message startswith 'HSMO_D365_UNREACHABLE' | summarize n = count() | where n >= 3" },
        @{ n = 'postings-failing'; sev = 2; every = '15m'; window = '1h'; what = 'A posting to D365FO failed (journal not written or not posted).'
           q = "traces | where message startswith 'HSMO_POSTING_FAILED'" },
        @{ n = 'backup-failed'; sev = 2; every = '1h'; window = '1h'; what = 'The nightly middleware backup failed.'
           q = "union (traces | where message startswith 'HSMO_BACKUP_FAILED'), (requests | where name == 'backupDaily' and tostring(success) in ('0', 'False', 'false'))" },
        @{ n = 'backup-missing'; sev = 2; every = '6h'; window = '2d'; what = 'No finished middleware backup in the last 26 hours.'
           q = "traces | where timestamp > ago(26h) | where message startswith 'HSMO_BACKUP_OK' | summarize n = count() | where n == 0" }
    )
    foreach ($r in $rules) {
        TryAz monitor scheduled-query create -g $ResourceGroup -n "$Name-$($r.n)" --scopes $insightsId --condition "count 'Q' > 0" `
            --condition-query "Q=$($r.q)" --evaluation-frequency $r.every --window-size $r.window --severity $r.sev `
            --action-groups $actionGroup --description $r.what
    }
} else {
    Write-Host 'No -AlertEmail: no alerts made. Re-run with -AlertEmail <admin address> to get them.' -ForegroundColor Yellow
}

# Deploy the built code (token-function.zip, or publish it now).
$zip = Join-Path $PSScriptRoot 'token-function.zip'
if (-not (Test-Path $zip)) { & (Join-Path $PSScriptRoot 'publish.ps1') }
Az functionapp deployment source config-zip -n $Name -g $ResourceGroup --src $zip -o none

# Kudu (13 Dec 2026): the deploy site only from -DeployIps; the app and the portal stay open to all.
# Without -DeployIps an earlier lock is kept as it is.
if ($DeployIps) {
    $old = @(Az functionapp config access-restriction show -n $Name -g $ResourceGroup --query "scmIpSecurityRestrictions[?starts_with(name || '', 'hsmo-deploy')].name" -o tsv)
    foreach ($rule in $old) { if ($rule) { Az functionapp config access-restriction remove -n $Name -g $ResourceGroup --scm-site true --rule-name $rule -o none } }
    for ($i = 0; $i -lt $DeployIps.Count; $i++) {
        Az functionapp config access-restriction add -n $Name -g $ResourceGroup --scm-site true --rule-name "hsmo-deploy-$($i + 1)" `
            --action Allow --ip-address $DeployIps[$i] --priority (100 + $i) -o none
    }
    $siteId = Az functionapp show -n $Name -g $ResourceGroup --query id -o tsv
    Az resource update --ids "$siteId/config/web" --set properties.scmIpSecurityRestrictionsUseMain=false properties.scmIpSecurityRestrictionsDefaultAction=Deny -o none
    Write-Host "Kudu: only from $($DeployIps -join ', ')."
} else {
    $locked = Az resource show --ids "$(Az functionapp show -n $Name -g $ResourceGroup --query id -o tsv)/config/web" --query properties.scmIpSecurityRestrictionsDefaultAction -o tsv
    if ($locked -ne 'Deny') { Write-Host 'Kudu (deploy site) is open to all addresses. Re-run with -DeployIps <your address>/32 to limit it.' -ForegroundColor Yellow }
}

# Key Vault references resolve when the app starts; a role given minutes ago may not have applied yet.
$refs = & $azCli rest --method get --url "https://management.azure.com$(Az functionapp show -n $Name -g $ResourceGroup --query id -o tsv)/config/configreferences/appsettings?api-version=2022-03-01" `
    --query "value[?properties.status != 'Resolved'].name" -o tsv 2>$null
if ($LASTEXITCODE -eq 0 -and $refs) {
    Write-Warning "Key Vault references not resolved yet ($($refs -join ', ')). In 5 minutes run: az functionapp restart -n $Name -g $ResourceGroup"
}

$url = "https://$hostName"
Write-Host ""
Write-Host "Middleware: $url" -ForegroundColor Green
Write-Host "  - make device setup codes in the portal: $url/api/portal"
Write-Host "App registrations to add in D365FO > System administration > Microsoft Entra applications:"
$apps | ForEach-Object { Write-Host "  $_" }
Write-Host "Check: POST $url/api/session with {} should answer 400 INVALID_REQUEST."
if ($FirebaseProjectId) { Write-Host "Push: the portal's GET $url/api/portal-api/admin/push-status (signed in as an admin) shows googleSignIn ok when Google is set up." }
Write-Host "Backups: nightly 02:10 UTC, $BackupKeepDays days. List or restore with ./restore.ps1 -Name $Name -ResourceGroup $ResourceGroup -List"
if ($AlertEmail) { Write-Host "Alerts: mailed to $AlertEmail (action group $Name-alerts). Azure mails that address once to say it was added. Until the first nightly backup, take one: ./restore.ps1 -Name $Name -ResourceGroup $ResourceGroup -Run" }
if ($HazardClients) { Write-Host "Hazard counts: POST $url/api/counts/hazard with a token for $HazardAudience from one of: $($HazardClients -join ', ')." }
