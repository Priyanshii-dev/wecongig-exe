<#
.SYNOPSIS
    Builds a single-file release of WeHearDiagnostic.exe and generates update-manifest.json.
.EXAMPLE
    .\scripts\publish-release.ps1 -Version "2.2.8" -BaseDownloadUrl "https://github.com/WeHear/WeConfigBluetoothAgent/releases/download/v2.2.8" -ReleaseNotes "Improved Bluetooth diagnostics and auto-update."
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$Version,

    [Parameter(Mandatory = $true)]
    [string]$BaseDownloadUrl,

    [string]$ReleaseNotes = "Bug fixes and improvements.",
    [string]$Channel = "stable",
    [switch]$Prerelease,
    [switch]$Mandatory,
    [string]$MinSupportedVersion = "",
    [string]$PrivateKeyPemPath = "",
    [string]$RuntimeIdentifier = "win-x64",
    [string]$OutputDir = ".\release-artifacts"
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$csprojPath = Join-Path $repoRoot "WeConfigBluetoothAgent\WeConfigBluetoothAgent.csproj"
$programCsPath = Join-Path $repoRoot "WeConfigBluetoothAgent\Program.cs"

# 1. Sync version in .csproj and Program.cs
Write-Host "Updating version to $Version in .csproj and Program.cs..."
$csprojContent = Get-Content $csprojPath -Raw
$csprojContent = $csprojContent -replace '<AssemblyVersion>.*?</AssemblyVersion>', "<AssemblyVersion>$Version.0</AssemblyVersion>"
$csprojContent = $csprojContent -replace '<FileVersion>.*?</FileVersion>', "<FileVersion>$Version.0</FileVersion>"
$csprojContent = $csprojContent -replace '<Version>.*?</Version>', "<Version>$Version</Version>"
$csprojContent = $csprojContent -replace '<InformationalVersion>.*?</InformationalVersion>', "<InformationalVersion>$Version</InformationalVersion>"
Set-Content -Path $csprojPath -Value $csprojContent -NoNewline

$programContent = Get-Content $programCsPath -Raw
$programContent = $programContent -replace 'public const string CURRENT_VERSION = ".*?";', "public const string CURRENT_VERSION = `"$Version`";"
Set-Content -Path $programCsPath -Value $programContent -NoNewline

# 2. Publish single-file executable
$publishDir = Join-Path $OutputDir $Version
New-Item -ItemType Directory -Force -Path $publishDir | Out-Null

Write-Host "Restoring WeHearDiagnostic ($RuntimeIdentifier)..."
dotnet restore $csprojPath -r $RuntimeIdentifier
if ($LASTEXITCODE -ne 0) {
    throw "dotnet restore failed with exit code $LASTEXITCODE"
}

Write-Host "Publishing WeHearDiagnostic ($RuntimeIdentifier)..."
dotnet publish $csprojPath `
    -c Release `
    -f net8.0-windows10.0.19041.0 `
    -r $RuntimeIdentifier `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -o $publishDir

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

$exePath = Join-Path $publishDir "WeHearDiagnostic.exe"
if (-not (Test-Path $exePath)) {
    throw "Published executable not found at $exePath"
}

# 3. Compute SHA-256 and size
$sha256 = (Get-FileHash -Path $exePath -Algorithm SHA256).Hash.ToLowerInvariant()
$size = (Get-Item $exePath).Length

# 4. Optional RSA-SHA256 signature
$signatureBase64 = ""
if (-not [string]::IsNullOrWhiteSpace($PrivateKeyPemPath) -and (Test-Path $PrivateKeyPemPath)) {
    Write-Host "Signing binary with RSA private key..."
    $pem = Get-Content $PrivateKeyPemPath -Raw
    $rsa = [System.Security.Cryptography.RSA]::Create()
    $rsa.ImportFromPem($pem)
    $bytes = [System.IO.File]::ReadAllBytes($exePath)
    $sigBytes = $rsa.SignData($bytes, [System.Security.Cryptography.HashAlgorithmName]::SHA256, [System.Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $signatureBase64 = [Convert]::ToBase64String($sigBytes)
    $rsa.Dispose()
}

# 5. Generate update-manifest.json
$downloadUrl = "$($BaseDownloadUrl.TrimEnd('/'))/WeHearDiagnostic.exe"
$manifest = [ordered]@{
    version = $Version
    releaseNotes = $ReleaseNotes
    publishedAt = (Get-Date).ToUniversalTime().ToString("o")
    mandatory = [bool]$Mandatory
    minSupportedVersion = $MinSupportedVersion
    channel = $Channel
    prerelease = [bool]$Prerelease
    platforms = @{
        $RuntimeIdentifier = [ordered]@{
            url = $downloadUrl
            sha256 = $sha256
            size = $size
            signature = $signatureBase64
        }
    }
}

$manifestPath = Join-Path $publishDir "update-manifest.json"
$manifest | ConvertTo-Json -Depth 5 | Set-Content -Path $manifestPath -Encoding UTF8

Write-Host ""
Write-Host "Release artifacts ready in: $publishDir"
Write-Host "  Executable : $exePath ($size bytes)"
Write-Host "  SHA-256    : $sha256"
Write-Host "  Manifest   : $manifestPath"
