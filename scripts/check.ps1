# SPDX-License-Identifier: GPL-2.0-or-later
# Can this PC use XBwake? Reads only, changes nothing, needs no administrator.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')
$installed = Get-InstalledVersion
$board = Get-CimInstance Win32_BaseBoard
$os = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
Write-Host "XBwake:             $(Format-Version (Get-SourceVersion)), $(if ($installed) { "installed: $(Format-Version $installed)" } else { 'not installed' })"
Write-Host "Motherboard:        $($board.Manufacturer) $($board.Product)"
Write-Host "Windows:            $((Get-CimInstance Win32_OperatingSystem).Caption), $($os.DisplayVersion), build $($os.CurrentBuild).$($os.UBR)"
$r = Get-Readiness
Show-Readiness $r
if ($r.Problems) { Write-Host "`nXBwake can't be installed on this PC as it is now. Nothing was changed."; exit 1 }
Write-Host "`nReady: nothing here stands in the way of installing XBwake. Nothing was changed." -ForegroundColor Green
