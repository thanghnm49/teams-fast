# Builds a distributable Windows x64 package of TeamsFast.
# Usage: powershell -File tools/publish.ps1 [-SelfContained] [-NoReadyToRun] [-Output artifacts]
#   Default: framework-dependent (needs the .NET 10 Desktop Runtime), ReadyToRun-compiled for faster startup.
#   -SelfContained bundles the runtime (no prerequisite, larger download).
param(
    [switch]$SelfContained,
    [switch]$NoReadyToRun,
    [string]$Output = 'artifacts',
    # .env to embed into TeamsFast.exe (public-client IDs only). Default: the local .env kept in the publish dir, else repo-root .env.
    [string]$ConfigFile
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src\TeamsFast.App\TeamsFast.App.csproj'
$flavor = if ($SelfContained) { 'self-contained' } else { 'framework-dependent' }
$publishDir = Join-Path $root "$Output\TeamsFast-win-x64-$flavor"
# A local .env next to a previously published exe is the user's config: keep it across rebuilds (it is never zipped).
$localEnv = Join-Path $publishDir '.env'
$savedEnv = if (Test-Path $localEnv) { [System.IO.File]::ReadAllBytes($localEnv) } else { $null }

# Resolve the config to embed BEFORE the publish dir is deleted. Values are never printed.
$tempConfig = $null
$embedPath = $null
if ($ConfigFile) {
    if (-not (Test-Path $ConfigFile)) { throw "ConfigFile not found: $ConfigFile" }
    $embedPath = (Resolve-Path $ConfigFile).Path
} elseif ($null -ne $savedEnv) {
    $tempConfig = Join-Path ([System.IO.Path]::GetTempPath()) ("teamsfast-embedded-" + [guid]::NewGuid().ToString('N') + '.env')
    [System.IO.File]::WriteAllBytes($tempConfig, $savedEnv)
    $embedPath = $tempConfig
} elseif (Test-Path (Join-Path $root '.env')) {
    $embedPath = (Resolve-Path (Join-Path $root '.env')).Path
}
if (Test-Path $publishDir) {
    $running = @(Get-Process TeamsFast -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($publishDir, [System.StringComparison]::OrdinalIgnoreCase) })
    if ($running.Count -gt 0) {
        if ($tempConfig -and (Test-Path $tempConfig)) { Remove-Item -Force $tempConfig }
        throw "TeamsFast is running from $publishDir (PID $($running.Id -join ', ')). Close it and retry; nothing was deleted."
    }
    Remove-Item -Recurse -Force $publishDir
}

$publishArgs = @(
    'publish', $project,
    '-c', 'Release',
    '-r', 'win-x64',
    '-o', $publishDir,
    "--self-contained=$([bool]$SelfContained)".ToLowerInvariant(),
    "-p:PublishReadyToRun=$((-not $NoReadyToRun).ToString().ToLowerInvariant())",
    '-p:DebugType=none',
    '-p:GenerateDocumentationFile=false'
)
if ($embedPath) {
    $publishArgs += "-p:EmbeddedConfigFile=$embedPath"
    "Embedded config: $embedPath"
} else {
    Write-Warning 'No config to embed (pass -ConfigFile, or keep a .env in the publish dir / repo root). The build will need a .env at runtime.'
}
try {
    & dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

# Never ship a filled-in .env; only the template.
Get-ChildItem $publishDir -Filter '.env' -File -ErrorAction SilentlyContinue | Remove-Item -Force

$zip = "$publishDir.zip"
if (Test-Path $zip) { Remove-Item -Force $zip }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($publishDir, $zip, [System.IO.Compression.CompressionLevel]::Optimal, $false)
} finally {
    if ($tempConfig -and (Test-Path $tempConfig)) { Remove-Item -Force $tempConfig }
    if ($null -ne $savedEnv) {
        New-Item -ItemType Directory -Force $publishDir | Out-Null
        [System.IO.File]::WriteAllBytes($localEnv, $savedEnv)
        "Kept existing local config: $localEnv (not included in the archive)"
    }
}
$size = (Get-ChildItem $publishDir -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
"Published $flavor build: $publishDir ({0:N1} MB), archive: $zip" -f $size
