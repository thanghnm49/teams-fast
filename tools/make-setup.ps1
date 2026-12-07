# Builds the per-user Windows installer (Inno Setup 6) from the framework-dependent publish output.
# Usage: powershell -File tools/make-setup.ps1 [-SkipPublish] [-ConfigFile <.env>]
#   The config (AZURE_CLIENT_ID / AZURE_TENANT_ID...) is embedded into TeamsFast.exe so the installed app runs without a .env.
#   Output: artifacts/installer/TeamsFast-Setup-<version>.exe
param(
    [switch]$SkipPublish,
    [string]$ConfigFile
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
function Test-ConfigFile([string]$path) {
    $map = @{}
    foreach ($line in Get-Content $path) {
        if ($line -match '^\s*(?:export\s+)?(AZURE_CLIENT_ID|AZURE_TENANT_ID)\s*=\s*(.*?)\s*$') {
            $map[$Matches[1]] = $Matches[2].Trim('"', "'")
        }
    }
    foreach ($k in 'AZURE_CLIENT_ID', 'AZURE_TENANT_ID') {
        $g = [guid]::Empty
        $v = $map[$k]
        if ([string]::IsNullOrWhiteSpace($v)) { return "$k is missing or empty" }
        if ([guid]::TryParse($v, [ref]$g) -and $g -eq [guid]::Empty) { return "$k is the empty GUID" }
    }
    return $null
}

if (-not $SkipPublish) {
    $cfg = $ConfigFile
    if (-not $cfg) {
        $saved = Join-Path $root 'artifacts\TeamsFast-win-x64-framework-dependent\.env'
        if (Test-Path $saved) { $cfg = $saved } elseif (Test-Path (Join-Path $root '.env')) { $cfg = Join-Path $root '.env' }
    }
    if (-not $cfg -or -not (Test-Path $cfg)) { throw 'No config to embed. Pass -ConfigFile <path to .env> (needs AZURE_CLIENT_ID and AZURE_TENANT_ID).' }
    $problem = Test-ConfigFile $cfg
    if ($problem) { throw "Config $cfg is not usable: $problem." }
    & powershell -NoProfile -File (Join-Path $PSScriptRoot 'publish.ps1') -ConfigFile $cfg
    if ($LASTEXITCODE -ne 0) { throw "publish.ps1 failed ($LASTEXITCODE)" }
}
$source = Join-Path $root 'artifacts\TeamsFast-win-x64-framework-dependent'
$exe = Join-Path $source 'TeamsFast.exe'
if ($SkipPublish) { Write-Warning '-SkipPublish: cannot verify that the existing build has an embedded config.' }
if (-not (Test-Path $exe)) { throw "Missing $exe; run without -SkipPublish." }

# Version: numeric part of the exe's ProductVersion (drops the +commit suffix), else Directory.Build.props.
$version = ((Get-Item $exe).VersionInfo.ProductVersion -split '[+-]')[0]
if (-not $version) {
    $props = Get-Content (Join-Path $root 'Directory.Build.props') -Raw
    if ($props -match '<Version>([^<]+)</Version>') { $version = $Matches[1] } else { throw 'Cannot determine version.' }
}

$candidates = @(
    (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
    (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
    (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
)
$iscc = $candidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
if (-not $iscc) { $cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue; if ($cmd) { $iscc = $cmd.Source } }
if (-not $iscc) { throw 'ISCC.exe (Inno Setup 6) not found.' }

$outDir = Join-Path $root 'artifacts\installer'
New-Item -ItemType Directory -Force $outDir | Out-Null
& $iscc "/DSourceDir=$source" "/DAppVersion=$version" "/DOutputDir=$outDir" "/DIconFile=$(Join-Path $root 'assets\app.ico')" (Join-Path $PSScriptRoot 'installer\TeamsFast.iss')
if ($LASTEXITCODE -ne 0) { throw "ISCC failed ($LASTEXITCODE)" }
$setup = Join-Path $outDir "TeamsFast-Setup-$version.exe"
"Installer: $setup ({0:N1} MB), version $version" -f ((Get-Item $setup).Length / 1MB)
