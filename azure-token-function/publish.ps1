<#
.SYNOPSIS
  Builds token-function.zip - the C# Function App, ready to deploy (setup.ps1, or
  az functionapp deployment source config-zip). Needs the .NET 10 SDK.
#>
$ErrorActionPreference = 'Stop'
$out = Join-Path $PSScriptRoot 'publish'
$zip = Join-Path $PSScriptRoot 'token-function.zip'
Remove-Item $out, $zip -Recurse -Force -ErrorAction SilentlyContinue
# The count control portal (../portal, React): built into TokenFunction/wwwroot/portal, which the
# Function App serves at /api/portal/.
$portal = Join-Path $PSScriptRoot '..\portal'
if (Test-Path (Join-Path $portal 'package.json')) {
    Push-Location $portal
    # npm prints warnings on stderr; Windows PowerShell would stop on them. The exit codes decide.
    $ErrorActionPreference = 'Continue'
    try {
        npm ci --no-fund --no-audit
        if ($LASTEXITCODE -ne 0) { throw 'portal: npm ci failed' }
        npm run build
        if ($LASTEXITCODE -ne 0) { throw 'portal: build failed' }
    } finally { Pop-Location; $ErrorActionPreference = 'Stop' }
}
dotnet test (Join-Path $PSScriptRoot 'TokenFunction.Tests') --nologo
if ($LASTEXITCODE -ne 0) { throw 'tests failed - nothing published' }
dotnet publish (Join-Path $PSScriptRoot 'TokenFunction') -c Release -o $out --nologo
if ($LASTEXITCODE -ne 0) { throw 'publish failed' }
# Not Compress-Archive: it writes no folder entries, and Azure's check wants the .azurefunctions
# folder itself at the root of the zip ("Cannot find required .azurefunctions directory").
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$archive = [System.IO.Compression.ZipFile]::Open($zip, 'Create')
try {
    Get-ChildItem $out -Recurse -Force | Sort-Object FullName | ForEach-Object {
        $rel = $_.FullName.Substring($out.Length + 1).Replace([IO.Path]::DirectorySeparatorChar, '/')
        if ($_.PSIsContainer) { [void]$archive.CreateEntry($rel + '/') }
        else { [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $_.FullName, $rel) }
    }
} finally { $archive.Dispose() }
Write-Host "Built $zip"
