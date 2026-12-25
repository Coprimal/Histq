<#
.SYNOPSIS
    Builds the Windows port inside the Windows VM (VMPal; Windows PowerShell 5.1), as the CI package and test jobs do.

.DESCRIPTION
    Run by windows/scripts/vm-build.sh on the Mac, which first builds the Rust core's DLLs and mirrors them
    (core\out\windows-<arch>) with the sources to the shared Z:\Downloads\HistqBuild-src. This script mirrors them
    onto C:\Build\Histq\src (robocopy /MIR keeps the timestamps, so MSBuild stays incremental, and deletes removed
    files; bin and obj stay), then publishes the unpackaged self-contained app per architecture to
    C:\Build\Histq\out\<arch>\app, with vm-install.ps1 beside it (the layout of a CI artifact, so vm-install.ps1
    -Folder C:\Build\Histq\out\<arch> installs it).
    NuGet packages live in C:\Build\Histq\nuget. Builds on C:, never on Z:.

.PARAMETER Arch
    arm64, x64 or both. x64 is cross-published on this ARM64 host.

.PARAMETER Configuration
    Debug or Release. Release also compiles the QA flags (-p:HistqQa=true), as CI does.

.PARAMETER Test
    Also run the Histq.Core and Histq.Platform tests (natively, arm64), as the CI test jobs do.

.PARAMETER Pack
    Release pack with Velopack (vpk), per architecture, into C:\Build\Histq\releases\<Version>\win-<arch>, then
    build-info.json and a copy to Z:\Downloads\HistqRelease\<Version>. Release only, never HistqQa (HistqRelease=true
    makes MSBuild refuse both). Refuses a dirty tree unless -Version ends in -dev. The Bitbucket client secret is read
    by MSBuild from HISTQ_BITBUCKET_CLIENT_SECRET (set by vm-build.sh --env), never printed.

.PARAMETER Version
    The pack's version (required with -Pack): X.Y.Z, or 0.0.<n>-dev for a dev pack.

.PARAMETER UpdateOverride
    Dev packs only: compiles UPDATE_URL_OVERRIDE (-p:HistqUpdateOverride=true).

.PARAMETER Commit
    The Mac commit sha, set by vm-build.sh (the mirror has no .git); recorded in build-info.json.

.PARAMETER Clean
    Set by vm-build.sh when git status --porcelain was empty for windows, scripts/make-fixtures.sh and the Rust
    core's sources (core, Cargo.toml, Cargo.lock, rust-toolchain.toml).

.PARAMETER NoApp
    Skip the app publish (with -Test: tests only).
#>
param(
    [ValidateSet('arm64', 'x64', 'both')] [string] $Arch = 'arm64',
    [ValidateSet('Debug', 'Release')] [string] $Configuration = 'Debug',
    [switch] $Test,
    [switch] $NoApp,
    [switch] $Pack,
    [string] $Version,
    [switch] $UpdateOverride,
    [string] $Commit,
    [switch] $Clean
)

$ErrorActionPreference = 'Stop'
$source = 'Z:\Downloads\HistqBuild-src'
$root = 'C:\Build\Histq'
$src = Join-Path $root 'src'

$env:Path = "$env:Path;C:\Program Files\dotnet"
$env:NUGET_PACKAGES = Join-Path $root 'nuget'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
# CI runs with core.autocrlf false (Git for Windows defaults to true): set it for this process only.
$env:GIT_CONFIG_COUNT = '1'
$env:GIT_CONFIG_KEY_0 = 'core.autocrlf'
$env:GIT_CONFIG_VALUE_0 = 'false'

function Invoke-Step([string] $name, [scriptblock] $block) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $global:LASTEXITCODE = 0
    & $block
    if ($global:LASTEXITCODE -ne 0) { throw "$name failed (exit $global:LASTEXITCODE)" }
    '==> {0}: {1:N1} s' -f $name, $sw.Elapsed.TotalSeconds
}

function Get-PeMachine([string] $path) {
    $fs = [IO.File]::OpenRead($path)
    try {
        $br = New-Object IO.BinaryReader($fs)
        $fs.Position = 0x3C
        $fs.Position = $br.ReadInt32() + 4
        return [int]$br.ReadUInt16()
    } finally { $fs.Dispose() }
}

if (-not (Test-Path -LiteralPath $source)) { throw "No sources at ${source}: run windows/scripts/vm-build.sh on the Mac" }
New-Item -ItemType Directory -Force -Path $src | Out-Null
robocopy $source $src /MIR /XD bin obj /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) { throw "robocopy failed (exit $LASTEXITCODE)" }
Set-Location (Join-Path $src 'windows')

if ($Pack) {
    if ($NoApp) { throw '-Pack cannot be combined with -NoApp' }
    if (-not $Version) { throw '-Pack needs -Version' }
    # Used in paths and MSBuild properties: only X.Y.Z or 0.0.<n>-dev (no separators, ';' or spaces).
    if ($Version -cnotmatch '^([0-9]+\.[0-9]+\.[0-9]+|0\.0\.[0-9]+-dev)\z') { throw "-Version must be X.Y.Z or 0.0.<n>-dev, got '$Version'" }
    if ($PSBoundParameters.ContainsKey('Configuration') -and $Configuration -ne 'Release') { throw '-Pack is Release only' }
    $Configuration = 'Release'
    $isDev = $Version.EndsWith('-dev')
    if (-not $Clean -and -not $isDev) { throw 'Refusing a release pack from a dirty tree (only a -dev version may)' }
    if ($UpdateOverride -and -not $isDev) { throw '-UpdateOverride needs a -dev version' }
    $releaseRoot = Join-Path $root "releases\$Version"
    if (Test-Path -LiteralPath $releaseRoot) { Remove-Item -LiteralPath $releaseRoot -Recurse -Force }
    # vpk at the version pinned in .config/dotnet-tools.json, installed under C:\Build\Histq\tools.
    $vpkVersion = (Get-Content -Raw '.config\dotnet-tools.json' | ConvertFrom-Json).tools.vpk.version
    $tools = Join-Path $root 'tools'
    $vpk = Join-Path $tools 'vpk.exe'
    if (Test-Path -LiteralPath $vpk) {
        Invoke-Step 'update vpk' { dotnet tool update vpk --tool-path $tools --version $vpkVersion }
    } else {
        Invoke-Step 'install vpk' { dotnet tool install vpk --tool-path $tools --version $vpkVersion }
    }
}

if (-not $NoApp) {
    $arches = if ($Arch -eq 'both') { @('arm64', 'x64') } else { @($Arch) }
    foreach ($a in $arches) {
        $platform = if ($a -eq 'arm64') { 'ARM64' } else { 'x64' }
        $stage = Join-Path $root "out\$a"
        $app = Join-Path $stage 'app'
        # A clean folder each time, so a file the app no longer ships does not linger.
        if (Test-Path -LiteralPath $app) { Remove-Item -LiteralPath $app -Recurse -Force }
        $common = @('-c', $Configuration, '-r', "win-$a", "-p:Platform=$platform", '-o', $app, '-v', 'q', '-nologo')
        # histq-askpass.exe first, into the same folder: where a shared runtime file differs, the App's copy stays.
        Invoke-Step "publish askpass $a" { dotnet publish src/Histq.AskPass/Histq.AskPass.csproj @common }
        $appArgs = @('src/Histq.App/Histq.App.csproj') + $common
        if ($Pack) {
            $appArgs += '-p:HistqRelease=true', "-p:Version=$Version"
            if ($UpdateOverride) { $appArgs += '-p:HistqUpdateOverride=true' }
        } elseif ($Configuration -eq 'Release') { $appArgs += '-p:HistqQa=true' }
        Invoke-Step "publish app $a" { dotnet publish @appArgs }

        $expected = if ($a -eq 'arm64') { 0xAA64 } else { 0x8664 }
        $errors = @()
        foreach ($name in 'Histq.exe', 'histq-askpass.exe', 'histq_ffi.dll', 'Microsoft.WindowsAppRuntime.dll', 'Microsoft.ui.xaml.dll') {
            $path = Join-Path $app $name
            if (-not (Test-Path -LiteralPath $path)) { $errors += "missing $name"; continue }
            if ($name -ne 'Microsoft.WindowsAppRuntime.dll' -and (Get-PeMachine $path) -ne $expected) {
                $errors += ('{0}: machine 0x{1:X4}, expected 0x{2:X4}' -f $name, (Get-PeMachine $path), $expected)
            }
        }
        if (-not (Get-ChildItem -LiteralPath $app -File -Filter '*.pri')) { $errors += 'no *.pri' }
        if ($errors) { throw "App folder check failed for ${a}: $($errors -join '; ')" }
        Copy-Item -LiteralPath (Join-Path $src 'windows\scripts\vm-install.ps1') -Destination $stage -Force
        "==> $a app OK: $app"

        if ($Pack) {
            $out = Join-Path $releaseRoot "win-$a"
            # No --skipVeloAppCheck: Program.cs runs VelopackApp. No --framework: the app imports no VC runtime (P0a).
            Invoke-Step "vpk pack $a" {
                & $vpk pack --packId Histq --packTitle Histq --packVersion $Version --packDir $app --mainExe Histq.exe `
                    --icon (Join-Path $src 'windows\src\Histq.App\Assets\Histq.ico') --runtime "win-$a" --channel "win-$a" --outputDir $out
            }
        }
    }
}

if ($Test) {
    $askpass = Join-Path $root 'askpass'
    Invoke-Step 'build askpass for tests' {
        dotnet build src/Histq.AskPass/Histq.AskPass.csproj -c Debug -r win-arm64 -o $askpass -v q -nologo
    }
    $env:HISTQ_ASKPASS_EXE = Join-Path $askpass 'histq-askpass.exe'
    Invoke-Step 'Histq.Core.Tests' { dotnet test tests/Histq.Core.Tests/Histq.Core.Tests.csproj -nologo }
    Invoke-Step 'Histq.Platform.Tests' { dotnet test tests/Histq.Platform.Tests/Histq.Platform.Tests.csproj -nologo }
}

if ($Pack) {
    $assets = [ordered]@{}
    Get-ChildItem -LiteralPath $releaseRoot -Recurse -File | ForEach-Object {
        $assets[$_.FullName.Substring($releaseRoot.Length + 1)] = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    }
    [ordered]@{ version = $Version; commit = $Commit; clean = [bool]$Clean; sha256 = $assets } |
        ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $releaseRoot 'build-info.json') -Encoding UTF8
    $share = "Z:\Downloads\HistqRelease\$Version"
    if (Test-Path -LiteralPath $share) { Remove-Item -LiteralPath $share -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $share | Out-Null
    Copy-Item -Path (Join-Path $releaseRoot '*') -Destination $share -Recurse
    "==> pack OK: $releaseRoot (copied to $share)"
}
