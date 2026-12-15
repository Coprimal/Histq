<#
.SYNOPSIS
    Builds the Windows port inside the VMPal VM "WinVM2" (Windows PowerShell 5.1), as the CI package and test jobs do.

.DESCRIPTION
    Run by windows/scripts/vm-build.sh on the Mac, which first mirrors the sources to the shared
    Z:\Downloads\HistqBuild-src. This script mirrors them onto C:\Build\Histq\src (robocopy /MIR keeps the
    timestamps, so MSBuild stays incremental, and deletes removed files; bin and obj stay), then publishes the
    unpackaged self-contained app per architecture to C:\Build\Histq\out\<arch>\app, with vm-install.ps1 beside
    it (the layout of a CI artifact, so vm-install.ps1 -Folder C:\Build\Histq\out\<arch> installs it).
    NuGet packages live in C:\Build\Histq\nuget. Builds on C:, never on Z:.

.PARAMETER Arch
    arm64, x64 or both. x64 is cross-published on this ARM64 host.

.PARAMETER Configuration
    Debug or Release. Release also compiles the QA flags (-p:HistqQa=true), as CI does.

.PARAMETER Test
    Also run the Histq.Core and Histq.Platform tests (natively, arm64), as the CI test jobs do.

.PARAMETER NoApp
    Skip the app publish (with -Test: tests only).
#>
param(
    [ValidateSet('arm64', 'x64', 'both')] [string] $Arch = 'arm64',
    [ValidateSet('Debug', 'Release')] [string] $Configuration = 'Debug',
    [switch] $Test,
    [switch] $NoApp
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
        if ($Configuration -eq 'Release') { $appArgs += '-p:HistqQa=true' }
        Invoke-Step "publish app $a" { dotnet publish @appArgs }

        $expected = if ($a -eq 'arm64') { 0xAA64 } else { 0x8664 }
        $errors = @()
        foreach ($name in 'Histq.exe', 'histq-askpass.exe', 'Microsoft.WindowsAppRuntime.dll', 'Microsoft.ui.xaml.dll') {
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
