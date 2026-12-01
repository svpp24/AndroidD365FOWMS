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

  Storage: the item sync cache (hsmo-sku) and the hub's files (hsmo-hub) are blob containers the
  code makes itself in the Function App's storage account; tables likewise.

.EXAMPLE
  ./setup.ps1 -Name func-contoso-mobileops-token-prod-weu -ResourceGroup rg-contoso-mobileops-prod-weu -Location westeurope -D365Urls https://contoso.operations.dynamics.com -AppCount 3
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
    [string] $HazardAudience
)
$ErrorActionPreference = 'Stop'
function Az { $out = & az @args; if ($LASTEXITCODE -ne 0) { throw "az $($args -join ' ') failed" }; $out }
function Exists { & az @args -o none 2>$null; return ($LASTEXITCODE -eq 0) }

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

Az functionapp config appsettings set -n $Name -g $ResourceGroup -o none --settings `
    "TENANT_ID=$tenant" "D365_URLS=$($D365Urls -join ',')" `
    "APP_REGISTRATIONS=$json"

# The key that signs the gateway's device sessions: made once, kept on later runs (a new key only
# means every handheld quietly asks for a new session).
$hasKey = Az functionapp config appsettings list -n $Name -g $ResourceGroup --query "[?name=='SESSION_KEY'] | length(@)" -o tsv
if ($hasKey -ne '1') {
    $bytes = New-Object byte[] 32
    [System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    Az functionapp config appsettings set -n $Name -g $ResourceGroup -o none --settings "SESSION_KEY=$([Convert]::ToBase64String($bytes))"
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
    Az functionapp config appsettings set -n $Name -g $ResourceGroup -o none --settings @push
}

# Hazard counts from an outside system (optional).
if ($HazardClients) {
    if (-not $HazardAudience) { throw '-HazardClients needs -HazardAudience too.' }
    Az functionapp config appsettings set -n $Name -g $ResourceGroup -o none --settings "HAZARD_API_CLIENTS=$($HazardClients -join ',')" "HAZARD_API_AUDIENCE=$HazardAudience"
}

# Deploy the built code (token-function.zip, or publish it now).
$zip = Join-Path $PSScriptRoot 'token-function.zip'
if (-not (Test-Path $zip)) { & (Join-Path $PSScriptRoot 'publish.ps1') }
Az functionapp deployment source config-zip -n $Name -g $ResourceGroup --src $zip -o none

$url = "https://" + (Az functionapp show -n $Name -g $ResourceGroup --query defaultHostName -o tsv)
Write-Host ""
Write-Host "Middleware: $url" -ForegroundColor Green
Write-Host "  - make device setup codes in the portal: $url/api/portal"
Write-Host "App registrations to add in D365FO > System administration > Microsoft Entra applications:"
$apps | ForEach-Object { Write-Host "  $_" }
Write-Host "Check: POST $url/api/session with {} should answer 400 INVALID_REQUEST."
if ($FirebaseProjectId) { Write-Host "Push: the portal's GET $url/api/portal-api/admin/push-status (signed in as an admin) shows googleSignIn ok when Google is set up." }
if ($HazardClients) { Write-Host "Hazard counts: POST $url/api/counts/hazard with a token for $HazardAudience from one of: $($HazardClients -join ', ')." }
