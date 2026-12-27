# SPDX-License-Identifier: GPL-2.0-or-later
# Puts the adapter back on Microsoft's driver and removes XBwake's driver entry and certificate.
# Used by uninstall.ps1. Safe to run more than once. Needs an administrator.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')
if (-not (Test-Admin)) { throw 'This needs an administrator.' }

$problems = @()
foreach ($p in @(Get-WakePackage)) {
    & pnputil.exe /delete-driver $p /uninstall | Out-Host
    if ($LASTEXITCODE -notin 0, 3010) { $problems += "pnputil could not remove $p (exit $LASTEXITCODE)" }
}
& pnputil.exe /scan-devices | Out-Host

if (Get-Adapter) {
    if (-not (Wait-AdapterService 'mt7612US')) {
        Write-Host "Windows did not pick Microsoft's driver by itself; installing it from the backup."
        if (Test-Backup) {
            & pnputil.exe /add-driver (Join-Path $BackupDir 'mt7612us_rl.inf') /install | Out-Host
            & pnputil.exe /scan-devices | Out-Host
        } else { $problems += 'the driver backup is missing or changed' }
        if (-not (Wait-AdapterService 'mt7612US')) { $problems += "adapter driver is '$(Get-AdapterService)', status '$((Get-Adapter).Status)'; expected mt7612US and OK" }
    }
} else { Write-Host 'The adapter is not plugged in, so its driver could not be checked.' }

# Certificates go last, after the driver entries that used them
$left = @(Get-WakePackage)
if ($left) { $problems += "driver entry still installed: $($left -join ', ')" }
Get-WakeCertificate | Remove-Item -Force
if (Get-WakeCertificate) { $problems += 'the XBwake certificate is still trusted' }

if ($problems) {
    $problems | ForEach-Object { Write-Host "PROBLEM: $_" -ForegroundColor Red }
    throw 'The adapter is not fully restored. Unplug it, wait 5 seconds, plug it back in and run the uninstaller again.'
}
Write-Host "Only Microsoft's adapter driver is left."
