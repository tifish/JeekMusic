# Launch the staged daily Windows player on the user's interactive desktop,
# detached from any agent/exebox Job Object.
[CmdletBinding()]
param(
    [switch]$StopExisting,
    [int]$WaitSeconds = 10
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$exe = Join-Path $root 'bin\JeekMusic.exe'
$legacy = Join-Path $root 'output\JeekMusic.exe'

if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) {
    throw "Daily player is missing: $exe"
}

if ($StopExisting) {
    $targets = @($exe, $legacy)
    Get-Process -Name JeekMusic -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -in $targets } |
        ForEach-Object { Stop-Process -Id $_.Id -Force -ErrorAction Stop; $_.WaitForExit() }
}

# Delegate launch to the interactive desktop Explorer shell so the player runs
# on the user's main desktop and survives caller Job Object teardown.
& explorer.exe $exe

$deadline = [DateTime]::UtcNow.AddSeconds([Math]::Max(1, $WaitSeconds))
$running = $null
while ([DateTime]::UtcNow -lt $deadline) {
    $running = @(Get-Process -Name JeekMusic -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe })
    if ($running.Count -gt 0) { break }
    Start-Sleep -Milliseconds 250
}
if (-not $running -or $running.Count -eq 0) {
    throw "Daily player did not appear on the desktop within ${WaitSeconds}s: $exe"
}
foreach ($p in $running) {
    Write-Output "Started daily player on desktop: PID=$($p.Id) Path=$($p.Path)"
}
