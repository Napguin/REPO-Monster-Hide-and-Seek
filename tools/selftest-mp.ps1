# Two-player self test: starts R.E.P.O. twice (LocalMultiplayer mod with Photon app ids needed).
# Window 1 = host / monster, window 2 = hider. Both quit by themselves when the test is done.
# Usage: powershell -File tools\selftest-mp.ps1 -Profile "<profile>\BepInEx" [-Test host2] [-Game "<REPO folder>"]
#   -Test host  : the host is the monster (default)
#   -Test host2 : the other player is the monster, then the hunter of a Classic round
param(
    [Parameter(Mandatory = $true)][string]$Profile,
    [string]$Test = "host",
    [string]$Game = "C:\Program Files (x86)\Steam\steamapps\common\REPO"
)
$exe = Join-Path $Game "REPO.exe"
$preloader = Join-Path $Profile "core\BepInEx.Preloader.dll"
$log = Join-Path $Profile "LogOutput.log"
$common = @('--doorstop-enabled', 'true', '--doorstop-target-assembly', "`"$preloader`"",
            '-screen-fullscreen', '0', '-screen-width', '1280', '-screen-height', '720')

$start = Get-Date
$hostWindow = Start-Process -FilePath $exe -ArgumentList ($common + @('--hns-selftest', $Test)) -PassThru
Write-Host "Host started - waiting for its lobby ..."
$deadline = (Get-Date).AddMinutes(5)
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Seconds 3
    if ((Test-Path $log) -and (Get-Item $log).LastWriteTime -gt $start -and
        $(if ($hostWindow.HasExited) { Write-Host "The host window closed - see its report.txt"; exit 1 }; $true) -and
        (Select-String -Path $log -SimpleMatch "[SelfTest] host: lobby is open" -Quiet)) { break }
}
Start-Process -FilePath $exe -ArgumentList ($common + @('--hns-selftest', 'client'))
Write-Host "Hider started. Results: $Profile\HideAndSeekSelfTest\$Test\report.txt (and \client)"
