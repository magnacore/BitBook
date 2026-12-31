# SPDX-License-Identifier: GPL-3.0-or-later
#
# Checks a built BitBook-…-Windows-x64.zip without installing it (TODO 5.7d), as packaging/linux/smoke-test.sh checks the
# Linux packages: it unpacks the zip into a new folder and runs what it carries from there, with a BitBook folder inside
# it and nothing that leaves the machine:
#   - the CLI runs, and says soon that no daemon does (it used to wait for ever on Windows);
#   - the bundled .NET host finds its own runtimes, and the daemon runs on them, not on a system one;
#   - the daemon starts the bundled sidecar; an account is created through the CLI, and the daemon runs it;
#   - the bundled FFmpeg makes a profile photo, and the bundled libmpv loads;
#   - the sidecar goes when its daemon does;
#   - the desktop app starts through BitBook.cmd and keeps running, and starts its daemon without a console window.
# Nothing is deleted: the folder stays for a look.
#
# Usage: pwsh smoke-test.ps1 <BitBook-…-Windows-x64.zip> [<new work folder>]
param([Parameter(Mandatory)][string] $Package, [string] $Work)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false      # exit codes are checked by hand
$OutputEncoding = [Text.UTF8Encoding]::new($false)
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_ROOT = $null
$env:DOTNET_HOST_PATH = $null

function Fail([string] $Message) { throw "smoke-test: FAIL: $Message" }
function Step([string] $Message) { Write-Host "== $Message" }

# Waits up to $Seconds for $Condition to give something, and returns it.
function Await([int] $Seconds, [scriptblock] $Condition) {
    $end = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $end) {
        $found = & $Condition
        if ($found) { return $found }
        Start-Sleep -Milliseconds 500
    }
    return $null
}

$Package = (Resolve-Path $Package).Path
if (-not $Work) { $Work = Join-Path (Split-Path $Package) ('smoke-' + (Get-Date -Format 'yyyyMMdd-HHmmss')) }
if (Test-Path $Work) { Fail "$Work exists already" }
$null = New-Item -ItemType Directory $Work
Expand-Archive $Package (Join-Path $Work 'root')
$root = (Get-ChildItem (Join-Path $Work 'root') -Directory | Select-Object -First 1).FullName
$app = Join-Path $root 'app'
$cli = Join-Path $app 'bitbook.exe'

# The programs of this package that run now (never another BitBook's).
function Running([string] $Program) {
    $path = Join-Path $app $Program
    Get-CimInstance Win32_Process -Filter "Name = '$Program'" | Where-Object { $_.ExecutablePath -eq $path }
}

# A BitBook folder that keeps to this machine: no DHT, no mDNS, no relays.
function New-Folder([string] $Name) {
    $path = Join-Path $Work $Name
    $null = New-Item -ItemType Directory $path
    $toml = "[network]`nrelays = []`ndht = false`ndht_publish = false`ndht_public_bootstrap = false`nmdns = `"off`"`n"
    [IO.File]::WriteAllText((Join-Path $path 'bitbook.toml'), $toml)
    return $path
}

function Read-Log([string] $Path) { if (Test-Path $Path) { Get-Content $Path -Raw } else { '(no log)' } }

try {
    $folder = New-Folder 'BitBook'

    Step 'the CLI runs'
    $help = (& $cli --help 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 0 -or $help -notmatch 'invite') { Fail "bitbook --help: $help" }

    Step 'the CLI says soon that no daemon runs'
    $asked = Start-Process $cli -ArgumentList '--folder', $folder, 'status' -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput (Join-Path $Work 'none.out') -RedirectStandardError (Join-Path $Work 'none.err')
    $null = $asked.Handle      # kept, so the exit code can be read
    if (-not $asked.WaitForExit(20000)) { $asked.Kill(); Fail 'bitbook status waits for a daemon that is not there' }
    if ($asked.ExitCode -ne 3) { Fail "bitbook status without a daemon gave $($asked.ExitCode), not 3: $(Read-Log (Join-Path $Work 'none.err'))" }

    Step 'the private runtime'
    $runtimes = (& (Join-Path $app 'dotnet\dotnet.exe') --list-runtimes | Out-String)
    foreach ($name in 'Microsoft.NETCore.App', 'Microsoft.AspNetCore.App') {
        if ($runtimes -notmatch "(?m)^$([regex]::Escape($name)) 10\..*$([regex]::Escape($app))") { Fail "the bundled host doesn't find its $name`: $runtimes" }
    }

    Step 'the daemon starts, on the bundled runtime'
    $log = Join-Path $Work 'daemon.log'
    $daemon = Start-Process (Join-Path $app 'bitbookd.exe') -ArgumentList '--folder', $folder -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput $log -RedirectStandardError (Join-Path $Work 'daemon.err')
    $status = Await 60 {
        if ($daemon.HasExited) { Fail "the daemon exited: $(Read-Log $log) $(Read-Log (Join-Path $Work 'daemon.err'))" }
        $answer = (& $cli --folder $folder status 2>&1 | Out-String)
        if ($LASTEXITCODE -eq 0) { $answer }
    }
    if ($status -notmatch 'State: no identity') { Fail "unexpected status: $status" }
    $coreclr = (Get-Process -Id $daemon.Id).Modules | Where-Object ModuleName -eq 'coreclr.dll'
    if (-not $coreclr -or -not $coreclr.FileName.StartsWith((Join-Path $app 'dotnet'), [StringComparison]::OrdinalIgnoreCase)) {
        Fail "the daemon doesn't run on the bundled runtime: $($coreclr.FileName)"
    }

    Step 'an account, through the CLI'
    $made = ("smoke test passphrase`nsmoke test passphrase" | & $cli --folder $folder init --name Smoke --device-name 'Smoke PC' 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 0) { Fail "bitbook init: $made $(Read-Log $log)" }
    $status = (& $cli --folder $folder status 2>&1 | Out-String)
    if ($status -notmatch 'State: running') { Fail "not running after init: $status" }

    Step 'photos and videos: the bundled FFmpeg and libmpv'
    $photo = Join-Path $Work 'photo.png'
    & (Join-Path $app 'ffmpeg.exe') -hide_banner -loglevel error -nostdin -f lavfi -i testsrc=size=1200x900 -frames:v 1 $photo
    if ($LASTEXITCODE -ne 0) { Fail 'the bundled ffmpeg does not run' }
    $set = (& $cli --folder $folder profile set --name Smoke --photo $photo 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 0) { Fail "bitbook profile set --name Smoke --photo: $set" }
    if (-not (Get-ChildItem (Join-Path $folder 'feeds\main') -Recurse -Filter '*.webp')) { Fail 'the profile photo was not made' }
    $mpv = [Runtime.InteropServices.NativeLibrary]::Load((Join-Path $app 'libmpv-2.dll'))
    $null = [Runtime.InteropServices.NativeLibrary]::GetExport($mpv, 'mpv_client_api_version')

    Step 'the daemon runs the bundled sidecar, which goes when it does'
    $sidecar = Await 30 { Running 'bitbook-net.exe' | Where-Object ParentProcessId -eq $daemon.Id }
    if (-not $sidecar) { Fail 'no bitbook-net from the package runs under the daemon' }
    Stop-Process -Id $daemon.Id -Force
    if (-not (Await 30 { -not (Running 'bitbook-net.exe') })) { Fail 'the sidecar outlives its daemon' }

    Step 'the desktop app starts through BitBook.cmd, and starts its daemon without a console window'
    $second = New-Folder 'Desktop'
    $null = Start-Process (Join-Path $root 'BitBook.cmd') -ArgumentList '--folder', $second -WindowStyle Hidden -PassThru
    if (-not (Await 60 { Running 'BitBook.Desktop.exe' })) { Fail 'BitBook.cmd did not start the app' }
    $background = Await 60 {
        if (-not (Running 'BitBook.Desktop.exe')) { Fail 'the desktop app exited' }
        Running 'bitbookd.exe'
    }
    if (-not $background) { Fail 'the desktop app did not start bitbookd from the package' }
    Start-Sleep -Seconds 5
    if (-not (Running 'BitBook.Desktop.exe')) { Fail 'the desktop app stopped' }
    if ((Get-Process -Id $background.ProcessId).MainWindowHandle -ne 0) { Fail 'the daemon opened a console window' }

    Write-Host "PASS ($Work)"
}
finally {
    foreach ($program in 'BitBook.Desktop.exe', 'bitbookd.exe', 'bitbook-net.exe') {
        Running $program | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
    }
}
