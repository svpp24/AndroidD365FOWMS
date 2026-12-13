<#
.SYNOPSIS
  Sets the Inventory hub portal's global admin password (user ID: admin).

.DESCRIPTION
  The global admin signs in to the portal without a user record, as portal admin in every company
  that has users - for first setup and for when no portal admin can sign in. Run by the customer's
  Azure admin, signed in with `az login`. The password is typed here twice (hidden) and only its
  PBKDF2 hash (SHA-1, 100,000 iterations, random salt, as the hub's PINs) is stored, in the Function
  App setting PORTAL_ADMIN_HASH. Nothing is printed. Run it again to change the password; -Remove
  turns the global admin off.

.EXAMPLE
  ./set-portal-admin.ps1 -Name func-contoso-mobileops-token-prod-weu -ResourceGroup rg-contoso-mobileops-prod-weu
#>
param(
    [Parameter(Mandatory)] [string] $Name,
    [Parameter(Mandatory)] [string] $ResourceGroup,
    [switch] $Remove
)
$ErrorActionPreference = 'Stop'
$azCli = (Get-Command az -CommandType Application | Select-Object -First 1).Source

if ($Remove) {
    $ErrorActionPreference = 'Continue'
    & $azCli functionapp config appsettings delete -n $Name -g $ResourceGroup --setting-names PORTAL_ADMIN_HASH -o none 2>$null
    if ($LASTEXITCODE -ne 0) { throw 'Removing PORTAL_ADMIN_HASH failed.' }
    Write-Host 'Global admin turned off.'
    return
}

function Read-Plain([string] $prompt) {
    $secure = Read-Host -Prompt $prompt -AsSecureString
    $ptr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
    try { return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr) }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr) }
}

$first = Read-Plain 'Global admin password (at least 8 characters)'
if ($first.Length -lt 8) { throw 'The password must be at least 8 characters.' }
if ((Read-Plain 'Type it again') -cne $first) { throw 'The two passwords differ. Nothing was changed.' }

# PBKDF2-HMAC-SHA256, 600,000 rounds (portal hardening, 13 Dec 2026); the middleware still reads older values.
$iterations = 600000
$salt = New-Object byte[] 16
[Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($salt)
$derive = New-Object Security.Cryptography.Rfc2898DeriveBytes($first, $salt, $iterations, [Security.Cryptography.HashAlgorithmName]::SHA256)
$hash = "sha256:{0}:{1}:{2}" -f $iterations, [Convert]::ToBase64String($salt), [Convert]::ToBase64String($derive.GetBytes(32))
$derive.Dispose(); $first = $null

# Through a JSON file, so the value never appears on a command line or the screen.
$file = Join-Path ([IO.Path]::GetTempPath()) ("hsmo-settings-" + [guid]::NewGuid().ToString('N') + '.json')
[IO.File]::WriteAllText($file, (@{ PORTAL_ADMIN_HASH = $hash } | ConvertTo-Json -Compress), (New-Object Text.UTF8Encoding $false))
try {
    $ErrorActionPreference = 'Continue'
    & $azCli functionapp config appsettings set -n $Name -g $ResourceGroup -o none --settings "@$file" 2>$null
    if ($LASTEXITCODE -ne 0) { throw 'Setting PORTAL_ADMIN_HASH failed (value not shown).' }
}
finally { Remove-Item $file -ErrorAction SilentlyContinue }
Write-Host 'Global admin password set. Sign in to the portal as user ID admin.'
