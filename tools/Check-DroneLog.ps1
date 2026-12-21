<#
.SYNOPSIS
    Post-flight log check for DroneTweaks + InfiniteAmmo drone behavior.
.DESCRIPTION
    Reads BepInEx LogOutput.log and asserts the markers that prove the drone
    pipeline ran: tracking, reassignments, drone rearms, no patch exceptions.
    Usage: after a test flight, run:
      powershell -File tools\Check-DroneLog.ps1
.PARAMETER LogPath
    Path to LogOutput.log. Defaults to the Steam install location.
#>
param(
    [string]$LogPath = "C:\Program Files (x86)\Steam\steamapps\common\Nuclear Option\BepInEx\LogOutput.log"
)

$ErrorActionPreference = "Stop"
if (-not (Test-Path $LogPath)) { throw "Log not found: $LogPath" }

$log = Get-Content $LogPath
function Count($pattern) { return @($log | Select-String -Pattern $pattern).Count }

$checks = @(
    @{ Name = "InfiniteAmmo loaded";        Pattern = "Infinite Ammo v";          Min = 1 }
    @{ Name = "DroneTweaks loaded";         Pattern = "Drone Tweaks v";           Min = 1 }
    @{ Name = "Drones tracked (DT)";        Pattern = "Tracking drone '";          Min = 1 }
    @{ Name = "Drones tracked (IA)";        Pattern = "Tracking friendly drone";  Min = 1 }
    @{ Name = "Drone rearms (IA)";          Pattern = "rearmed .*0 ->";           Min = 1 }
    @{ Name = "Target reassignments (DT)";  Pattern = "Reassigned ";               Min = 1 }
)

$fail = 0
foreach ($c in $checks) {
    $n = Count $c.Pattern
    $ok = $n -ge $c.Min
    if (-not $ok) { $fail++ }
    "{0}  {1}: {2}" -f ($(if ($ok) { "PASS" } else { "FAIL" })), $c.Name, $n
}

$exc = Count "Exception|Failed to patch|Harmony.*error"
"INFO  Exception/patch-error lines: $exc"
if ($exc -gt 0) { $fail++ }

if ($fail -gt 0) { Write-Host "`n$fail check(s) failed." -ForegroundColor Red; exit 1 }
Write-Host "`nAll checks passed." -ForegroundColor Green
