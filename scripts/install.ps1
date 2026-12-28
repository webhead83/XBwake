# SPDX-License-Identifier: GPL-2.0-or-later
# Installs or updates XBwake. Checks the PC, says what it will do and asks before changing anything.
#   -Preview  only check and explain
#   -Apply    used by the script itself, for the part that needs an administrator
param([switch]$Preview, [switch]$Apply)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot
. (Join-Path $PSScriptRoot 'common.ps1')
$exe = Join-Path $repo 'bin\XBwake.exe'

$version = Get-SourceVersion
$installed = Get-InstalledVersion
if (-not $Apply) { Write-Host "XBwake $(Format-Version $version)`n" }
$r = Get-Readiness
Show-Readiness $r
if ($r.Problems) { Write-Host "`nNothing was changed."; exit 1 }

if (-not $Apply) {
    Write-Host @"

$(if (-not $r.Update) { "This installs XBwake $(Format-Version $version):" }
  elseif ($installed.Revision -gt $version.Revision) { "NOTE: a NEWER version is installed. This replaces $(Format-Version $installed) with the OLDER $(Format-Version $version):" }
  elseif ($installed -eq $version) { "This installs the same version again, $(Format-Version $version). Your settings are kept:" }
  else { "This updates XBwake from $(Format-Version $installed) to $(Format-Version $version). Your settings are kept:" })
  1. Builds XBwake.exe on this PC from the source code in this folder.
  2. Copies it to $InstallDir, with a backup of Microsoft's adapter driver from this PC.
  3. Adds a second driver entry for the adapter, which uses Windows' own WinUSB. To make Windows accept it,
     a signing key is made on this PC, used once and thrown away. Its certificate becomes TRUSTED by this PC.
  4. Installs a background service that starts with Windows and runs with full system rights (SYSTEM).
  5. Adds XBwake to the Start menu, and its tray icon starts when anyone signs in.$(if (-not $r.Update) { "`n  6. Sets Nano mode to Automatic: nothing changes for other controllers until an Xbox Nano is switched on." })
XBwake is a test version without warranty. Your power settings are not changed. To remove all of this, use
Uninstall.cmd, or Settings > Apps > Installed apps.
"@
    if ($Preview) { Write-Host "`nPreview only: nothing was changed."; exit 0 }
    if ((Read-Host "`nInstall? Type y or n").Trim() -notin 'y', 'yes') { Write-Host 'Nothing was changed.'; exit 0 }
    & (Join-Path $PSScriptRoot 'build.ps1')
    $begun = Get-Date
    Write-Host 'Windows now asks for administrator rights. A second window does the rest; this can take a minute.'
    $code = Invoke-Elevated $PSCommandPath
    if ($code -eq -1) { Write-Host 'Nothing was changed.'; exit 1 }
    # Look at the result as well, not only at what the other window reported
    if ($code -or (Get-Service XBwake -ErrorAction SilentlyContinue).Status -ne 'Running') {
        Write-Host 'XBwake was NOT installed properly.' -ForegroundColor Red
        $log = Get-ChildItem (Join-Path $repo 'logs\*-install.log') -ErrorAction SilentlyContinue | Where-Object LastWriteTime -ge $begun | Select-Object -Last 1
        if ($log) {
            Select-String -LiteralPath $log.FullName -Pattern '^(FAILED|PROBLEM|Removing failed)' | ForEach-Object { Write-Host "  $($_.Line)" -ForegroundColor Red }
            Write-Host "Details: $($log.FullName)"
        }
        exit 1
    }
    # Through Explorer and from this window, so that the tray icon runs as the signed-in user and not as administrator
    Start-Process explorer.exe -ArgumentList "`"$MenuDir\XBwake.lnk`""
    Write-Host "XBwake $(Format-Version $version) is installed." -ForegroundColor Green
    Write-Host @"

Try it now:
  1. Save your work and turn the controller off (hold the Xbox button).
  2. Press Ctrl+Alt+S, or right-click the green XBwake icon near the clock and choose Sleep now.
     Windows may hide the icon behind the small arrow there.
  3. When the PC is asleep, press the Xbox button.
After a normal Windows sleep, wait about 90 seconds before you press the button.
You can delete this folder; keep it if you want to look at the installer's logs.
"@
    Show-VirtualPadOffer
    exit 0
}

if (-not (Test-Admin)) { throw 'This part needs an administrator. Use Install.cmd.' }
if (-not (Test-Path $exe)) { throw 'XBwake.exe is missing. Use Install.cmd.' }
$logs = Join-Path $repo 'logs'
New-Item -ItemType Directory -Force $logs | Out-Null
Start-Transcript -Path (Join-Path $logs "$(Get-Date -Format yyyyMMdd-HHmmss)-install.log") | Out-Null
$failed = $false
try {
    # An earlier version has to let go of its files first
    if (Get-Service XBwake -ErrorAction SilentlyContinue) { Stop-Service XBwake -Force }
    Get-Process XBwake -ErrorAction SilentlyContinue | Where-Object Path -eq (Join-Path $InstallDir 'XBwake.exe') | Stop-Process -Force
    Start-Sleep -Milliseconds 500

    $setup = Join-Path $InstallDir 'setup'
    New-Item -ItemType Directory -Force $setup, $BackupDir | Out-Null
    Copy-Item $exe $InstallDir -Force
    Get-Process XBwakeHome -ErrorAction SilentlyContinue | Stop-Process -Force
    if (Test-Path "$InstallDir\home") { Remove-Item -LiteralPath "$InstallDir\home" -Recurse -Force }
    Copy-Item (Join-Path $repo 'bin\home') $InstallDir -Recurse -Force       # only files; Windows learns about it from the settings window
    foreach ($f in 'common.ps1', 'restore-driver.ps1', 'uninstall.ps1') { Copy-Item (Join-Path $PSScriptRoot $f) $setup -Force }
    Copy-Item (Join-Path $repo 'LICENSE') $InstallDir -Force

    # Microsoft's driver, from this PC's own driver store
    if (-not (Test-Backup)) {
        & pnputil.exe /export-driver (Split-Path $r.Official[0] -Leaf) $BackupDir | Out-Host
        if (-not (Test-Backup)) { throw "The backup of Microsoft's driver is incomplete." }
    }
    Write-Host "Backup of Microsoft's driver: OK"

    if (-not $r.Update) {
        $pkg = New-SignedPackage (Join-Path $setup 'package')
        foreach ($store in 'Root', 'TrustedPublisher') { Import-Certificate -FilePath $pkg.Cer -CertStoreLocation "Cert:\LocalMachine\$store" | Out-Null }
        & pnputil.exe /add-driver $pkg.Inf | Out-Host
        if (@(Get-WakePackage).Count -ne 1) { throw 'Windows did not accept the XBwake driver entry.' }
        $bin = "`"$(Join-Path $InstallDir 'XBwake.exe')`" service"
        New-Service -Name XBwake -BinaryPathName $bin -DisplayName 'XBwake' -StartupType Automatic -Description 'Lets the Xbox button wake this PC from sleep.' | Out-Null
        & sc.exe failure XBwake reset= 86400 actions= restart/5000/restart/10000/restart/30000 | Out-Null
    }

    $shell = New-Object -ComObject WScript.Shell
    $app = Join-Path $InstallDir 'XBwake.exe'
    $ps = Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
    foreach ($s in @(
        @{ Path = "$MenuDir\XBwake.lnk"; Target = $app; Args = ''; Text = 'XBwake tray icon' },
        @{ Path = "$MenuDir\XBwake - Sleep now.lnk"; Target = $app; Args = 'sleep'; Text = 'Sleep so that the Xbox button wakes the PC' },
        @{ Path = "$MenuDir\XBwake - Uninstall.lnk"; Target = $ps; Args = "-NoProfile -ExecutionPolicy Bypass -File `"$setup\uninstall.ps1`""; Text = 'Remove XBwake from this PC' },
        @{ Path = "$MenuDir\Startup\XBwake.lnk"; Target = $app; Args = ''; Text = 'XBwake tray icon' })) {
        $l = $shell.CreateShortcut($s.Path)
        # Not the program's own folder, which the uninstaller has to be able to delete
        $l.TargetPath = $s.Target; $l.Arguments = $s.Args; $l.Description = $s.Text; $l.WorkingDirectory = $env:WINDIR; $l.IconLocation = "$app,0"
        $l.Save()
    }

    # So that Windows lists it under Settings > Apps > Installed apps
    New-Item -Path $UninstallKey -Force | Out-Null
    foreach ($e in @{
        DisplayName = 'XBwake'; DisplayVersion = "$version"; Publisher = 'XBwake'; DisplayIcon = "$app,0"; InstallLocation = $InstallDir
        InstallDate = Get-Date -Format yyyyMMdd; UninstallString = "`"$ps`" -NoProfile -ExecutionPolicy Bypass -File `"$setup\uninstall.ps1`""
    }.GetEnumerator()) { New-ItemProperty -Path $UninstallKey -Name $e.Key -Value $e.Value -PropertyType String -Force | Out-Null }
    $kb = [int]((Get-ChildItem $InstallDir -Recurse -File | Measure-Object Length -Sum).Sum / 1KB)
    foreach ($e in @{ NoModify = 1; NoRepair = 1; EstimatedSize = $kb }.GetEnumerator()) { New-ItemProperty -Path $UninstallKey -Name $e.Key -Value $e.Value -PropertyType DWord -Force | Out-Null }

    # The default for a new installation. An update keeps what the user chose, also when that is Off.
    if (-not $r.Update -and -not (Test-Path (Join-Path $InstallDir 'nano-mode-on'))) { New-Item -ItemType File -Force (Join-Path $InstallDir 'nano-mode-auto') | Out-Null }

    Start-Service XBwake
    $end = (Get-Date).AddSeconds(90)        # Nano mode may first wait for the controller to be switched off
    do { Start-Sleep -Milliseconds 500; $state = (& $app status | Out-String).Trim() } while ($state -notlike 'idle*' -and (Get-Date) -lt $end)
    Write-Host "Service says: $state"
    if ($state -notlike 'idle*') { throw 'The service did not start properly.' }
    Write-Host 'INSTALLED'
} catch {
    $failed = $true
    Write-Host "FAILED: $($_.Exception.Message)" -ForegroundColor Red
    if ($r.Update) {
        try { Start-Service XBwake } catch { }
        Write-Host 'The update did not finish. Run Install.cmd again, or Uninstall.cmd to remove XBwake.'
    } else {
        Write-Host 'Removing what was added...'
        try { & (Join-Path $PSScriptRoot 'uninstall.ps1') -Apply -Quiet } catch { Write-Host "Removing failed too: $($_.Exception.Message)" -ForegroundColor Red }
    }
} finally { Stop-Transcript | Out-Null; Start-Sleep -Seconds 5 }
if ($failed) { exit 1 }
exit 0
