# Runs AcerToolkit.exe --selftest (opens every page, logs errors, exits) and fails when a page didn't load.
# The app normally asks for administrator rights; RunAsInvoker starts it without them for this UI-only check.
param(
    [Parameter(Mandatory)] [string] $Exe,
    [string] $Screenshots
)

$ErrorActionPreference = 'Stop'
$log = Join-Path $env:LOCALAPPDATA 'AcerToolkit\log.txt'
Remove-Item $log -ErrorAction SilentlyContinue

$env:__COMPAT_LAYER = 'RunAsInvoker'
$arguments = @('--selftest')
if ($Screenshots) { $arguments += "`"$((New-Item -ItemType Directory -Force $Screenshots).FullName)`"" }
$process = Start-Process -FilePath (Resolve-Path $Exe) -ArgumentList $arguments -PassThru
if (-not $process.WaitForExit(120000)) {
    $process.Kill()
    throw 'The self-test did not finish within 2 minutes.'
}

if (Test-Path $log) { Get-Content $log }
if ($process.ExitCode -ne 0) { throw "The self-test failed (exit code $($process.ExitCode))." }
if (-not (Select-String -Path $log -Pattern 'Self-test finished: all pages OK' -Quiet)) { throw 'The self-test did not report success.' }
Write-Host 'Self-test passed.'
