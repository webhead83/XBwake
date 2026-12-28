# SPDX-License-Identifier: GPL-2.0-or-later
# Removes XBwake: service, tray icon, shortcuts, driver entry, certificate and files.
# Says what it will remove and asks first.
#   -Preview  only show what would be removed
#   -Apply    used by the script itself, for the part that needs an administrator
#   -Quiet    used by the installer when it cleans up after a failure
param([switch]$Preview, [switch]$Apply, [switch]$Quiet)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')
$links = "$MenuDir\XBwake.lnk", "$MenuDir\XBwake - Sleep now.lnk", "$MenuDir\XBwake - Uninstall.lnk", "$MenuDir\Startup\XBwake.lnk"

if (-not $Apply) {
    Write-Host 'This removes XBwake from this PC:'
    Write-Host "  Background service:  $(if (Get-Service XBwake -ErrorAction SilentlyContinue) { 'installed' } else { 'not found' })"
    Write-Host "  Shortcuts:           $(@($links | Where-Object { Test-Path $_ }).Count)"
    Write-Host "  Driver entry:        $(if ($p = @(Get-WakePackage)) { $p -join ', ' } else { 'not found' })"
    Write-Host "  Trusted certificate: $(if (Get-WakeCertificate) { 'installed' } else { 'not found' })"
    Write-Host "  Files:               $(if (Test-Path $InstallDir) { "$InstallDir, including its logs" } else { 'not found' })"
    Write-Host "  Installed apps list: $(if (Test-Path $UninstallKey) { 'listed' } else { 'not listed' })"
    Write-Host "The adapter goes back to using only Microsoft's driver."
    Write-Host 'Settings for full screen mode, signing in and the lock screen that you changed in XBwake go back to what they were.'
    Write-Host 'If XBwake allowed other home apps, restart the PC afterwards.'
    if ((Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon').AutoAdminLogon -eq '1') { Write-Host 'Automatic sign-in at startup is on and stays on. Switch it off in Autologon if you no longer want it.' }
    if ($Preview) { Write-Host "`nPreview only: nothing was changed."; exit 0 }
    if ((Read-Host "`nRemove XBwake? Type y or n").Trim() -notin 'y', 'yes') { Write-Host 'Nothing was changed.'; exit 0 }
    # Before the Steam home app is removed: Windows should not be left with a home app that is gone
    try { Restore-UserSettings } catch { Write-Host "Your full screen settings could not be put back: $($_.Exception.Message)" -ForegroundColor Yellow }
    $code = Invoke-Elevated $PSCommandPath
    if ($code -eq -1) { Write-Host 'XBwake was not removed. Only your full screen settings were put back, and the Steam home app was removed.'; if ($PSScriptRoot -like "$InstallDir*") { Read-Host 'Press Enter to close' | Out-Null }; exit 1 }
    if (-not $code -and ((Get-Service XBwake -ErrorAction SilentlyContinue) -or @(Get-WakePackage).Count -or (Get-WakeCertificate) -or (Test-Path $InstallDir) -or (Test-Path $UninstallKey))) { $code = 1 }
    if ($code) { Write-Host 'XBwake was not removed completely. Run the uninstaller again; it goes on where it stopped.' -ForegroundColor Red }
    else { Write-Host "XBwake is removed. Unplug the adapter, wait 5 seconds and plug it back in." -ForegroundColor Green }
    # Started from the Start menu, the window would close before anyone could read this
    if ($PSScriptRoot -like "$InstallDir*") { Read-Host 'Press Enter to close' | Out-Null }
    exit $code
}

if (-not (Test-Admin)) { throw 'This part needs an administrator. Use Uninstall.cmd.' }
try {
    $links | Where-Object { Test-Path $_ } | Remove-Item -Force
    if (Get-Service XBwake -ErrorAction SilentlyContinue) {
        Stop-Service XBwake -Force          # also puts Microsoft's driver back if a cycle was running
        & sc.exe delete XBwake | Out-Host
    }
    Get-Process XBwakeHome -ErrorAction SilentlyContinue | Stop-Process -Force
    # The signed-in user's own copy is gone already; this is for other users of this PC
    foreach ($p in @(Get-AppxPackage -AllUsers -Name $HomePackage)) {
        try { Remove-AppxPackage -Package $p.PackageFullName -AllUsers } catch { Write-Host "The Steam home app of another user could not be removed: $($_.Exception.Message)" -ForegroundColor Yellow }
    }
    Get-Process XBwake -ErrorAction SilentlyContinue | Where-Object Path -eq (Join-Path $InstallDir 'XBwake.exe') | Stop-Process -Force
    & (Join-Path $PSScriptRoot 'restore-driver.ps1')      # stops here if Microsoft's driver isn't back
    $exe = Join-Path $InstallDir 'XBwake.exe'
    if ((Test-Path $exe) -and (Test-Path 'HKLM:\SOFTWARE\XBwake\Before')) {
        # Before the program is deleted, because nothing else knows how to put these back
        $p = Start-Process $exe 'signin restore' -Wait -PassThru
        if ($p.ExitCode) { throw "The settings for the whole PC could not be put back (code $($p.ExitCode))." }
    }
    Start-Sleep -Milliseconds 500
    if (Test-Path $InstallDir) { Remove-Item -LiteralPath $InstallDir -Recurse -Force }
    if (Test-Path $UninstallKey) { Remove-Item -Path $UninstallKey -Recurse -Force }        # last, so that it can be tried again from there
    Write-Host 'XBwake is removed.'
} catch {
    if ($Quiet) { throw }
    Write-Host "PROBLEM: $($_.Exception.Message)" -ForegroundColor Red
    Read-Host 'Press Enter to close' | Out-Null
    exit 1
}
if (-not $Quiet) { exit 0 }
