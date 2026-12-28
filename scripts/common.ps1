# SPDX-License-Identifier: GPL-2.0-or-later
# Shared by the other scripts. Only defines functions and names.
$CertSubject = 'CN=XBwake local driver signing'
$Marker = 'XBOX-WAKE-TOGGLE-WINUSB'
$HardwareId = 'USB\VID_045E&PID_02FE'
$InstallDir = Join-Path $env:ProgramFiles 'XBwake'
$BackupDir = Join-Path $InstallDir 'backup\official-driver'
$MenuDir = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs'

$HomePackage = 'XBwake.SteamHome'      # the Steam home app, added to Windows from the settings window
$UninstallKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\XBwake'      # Settings > Apps > Installed apps

# The VERSION file holds version and build number as one line, such as 0.9.0.100. The build number
# goes up with every release and never starts again, so it tells which of two copies is newer.
function Get-SourceVersion([string]$Repo = (Split-Path $PSScriptRoot)) {
    $t = ([IO.File]::ReadAllText((Join-Path $Repo 'VERSION'))).Trim()
    if ($t -notmatch '^\d+\.\d+\.\d+\.\d+$') { throw "The VERSION file is damaged: '$t'" }
    [version]$t
}

function Get-InstalledVersion {
    $p = Join-Path $InstallDir 'XBwake.exe'
    if (Test-Path $p) { [version](Get-Item $p).VersionInfo.FileVersion }
}

function Format-Version([version]$v) { "$($v.ToString(3)) (build $($v.Revision))" }

# Where the update check looks: owner/name on GitHub, or empty
function Get-Repository([string]$Repo = (Split-Path $PSScriptRoot)) {
    $t = ([IO.File]::ReadAllText((Join-Path $Repo 'REPOSITORY'))).Trim()
    if ($t -and $t -notmatch '^[A-Za-z0-9-]+/[A-Za-z0-9._-]+$') { throw "The REPOSITORY file must hold owner/name: '$t'" }
    $t
}

# Puts version and address where the compiler can use them. Returns the file.
function New-VersionFile([string]$OutDir) {
    $v = Get-SourceVersion
    $f = Join-Path $OutDir 'Version.cs'
    [IO.File]::WriteAllText($f, "// Made from the VERSION and REPOSITORY files`r`nusing System.Reflection;`r`n[assembly: AssemblyVersion(`"$v`")]`r`n[assembly: AssemblyFileVersion(`"$v`")]`r`n[assembly: AssemblyInformationalVersion(`"$(Format-Version $v)`")]`r`nstatic class BuildInfo { public static readonly string Repository = `"$(Get-Repository)`"; }`r`n")
    $f
}

# Nano mode shows games a virtual controller. The driver for that is a separate project and optional.
$VirtualPadPage = 'https://github.com/nefarius/ViGEmBus/releases/tag/v1.22.0'
# Ask for the device itself: after an uninstall the service still says "Running" until the PC restarts.
function Test-DeviceInterface([guid]$Id) {
    if (-not ('XBwakeSetup.Interfaces' -as [type])) {
        Add-Type -Namespace XBwakeSetup -Name Interfaces -MemberDefinition @"
[System.Runtime.InteropServices.DllImport("cfgmgr32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
public static extern int CM_Get_Device_Interface_List_SizeW(out uint length, ref System.Guid id, string device, uint flags);
"@
    }
    $length = [uint32]0
    $code = [XBwakeSetup.Interfaces]::CM_Get_Device_Interface_List_SizeW([ref]$length, [ref]$Id, $null, 0)     # 0: only devices that are there now
    if ($code) { throw "Windows could not list its devices, code $code." }
    $length -gt 1
}
function Get-VirtualPad {
    if (Test-DeviceInterface '96e42b22-f5e9-42f8-b043-ed0f932f014f') { return 'ready' }
    $s = Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Services\ViGEmBus' -ErrorAction SilentlyContinue
    if (-not $s) { 'missing' } elseif ($s.DeleteFlag -eq 1) { 'removed' } else { 'stopped' }
}

# Only opens a web page, and only after a yes
function Show-VirtualPadOffer {
    $v = Get-VirtualPad
    if ($v -eq 'ready') { return }
    Write-Host ''
    if ($v -eq 'removed') { Write-Host "The virtual controller driver (ViGEmBus) was removed. If you have an Xbox Nano controller, restart the PC first and then install it again from $VirtualPadPage" -ForegroundColor Yellow; return }
    if ($v -eq 'stopped') { Write-Host 'The virtual controller driver (ViGEmBus) is installed but not running. Restart the PC before you use Nano mode.' -ForegroundColor Yellow; return }
    Write-Host 'Do you have an Xbox Nano controller?' -ForegroundColor Yellow
    Write-Host 'It only works in Nano mode, which needs one more thing: a virtual controller driver called ViGEmBus,'
    Write-Host 'by Nefarius Software Solutions. For all other controllers you can skip this.'
    Write-Host "Its page is $VirtualPadPage"
    if ((Read-Host 'Open that page now? Type y or n').Trim() -notin 'y', 'yes') { Write-Host 'Skipped. You can do this later from the XBwake icon: Nano mode > Automatic.'; return }
    Start-Process $VirtualPadPage
    Write-Host 'Download ViGEmBus_1.22.0_x64_x86_arm64.exe there and run it, then switch the Nano on. If games don''t see it, choose Nano mode > Automatic from the XBwake icon.'
}

# Puts back what the settings window changed for the signed-in user, unless it was changed again since.
# The part for the whole PC (signing in, lock screen, handheld) is done by "XBwake.exe signin restore".
function Restore-UserSettings {
    Restore-SteamSetting
    $notes = 'HKCU:\Software\XBwake\Before'
    $key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\GamingConfiguration'
    if (Test-Path $notes) { Restore-Notes $notes $key }
    # Never leave Windows with a home app that is about to be removed
    if ((Test-Path $key) -and "$((Get-Item $key).GetValue('GamingHomeApp'))" -like "${HomePackage}_*") {
        Set-ItemProperty -Path $key -Name GamingHomeApp -Value 'Microsoft.GamingApp_8wekyb3d8bbwe!Microsoft.Xbox.App'
    }
    # Added for this user only, so it is also removed as this user
    Get-Process XBwakeHome -ErrorAction SilentlyContinue | Stop-Process -Force
    Get-AppxPackage -Name $HomePackage | Remove-AppxPackage
    $mine = Join-Path $env:LOCALAPPDATA 'XBwake'
    foreach ($f in 'home', 'steam-home.log', 'steam-backup') { if (Test-Path "$mine\$f") { Remove-Item -LiteralPath "$mine\$f" -Recurse -Force } }
    if ((Test-Path $mine) -and -not (Get-ChildItem $mine -Force)) { Remove-Item -LiteralPath $mine -Force }
}
# Steam's guide button setting. XBwake.exe knows the file; Steam must be closed.
function Restore-SteamSetting([string]$exe = (Join-Path $InstallDir 'XBwake.exe')) {
    $key = 'HKCU:\Software\XBwake\SteamGuide'
    if (-not (Test-Path $exe) -or -not (Test-Path $key) -or -not (Get-Item $key).ValueCount) { return }
    $p = Start-Process $exe 'steam-restore' -Wait -PassThru
    if ($p.ExitCode -eq 3) {
        Write-Host 'XBwake switched on a setting in Steam, and Steam must be closed to put it back.' -ForegroundColor Yellow
        Read-Host 'Close Steam (Steam menu > Exit), then press Enter' | Out-Null
        $p = Start-Process $exe 'steam-restore' -Wait -PassThru
    }
    if ($p.ExitCode) { Write-Host 'Steam''s "Guide button focuses Steam" was left on. You can switch it off in Steam''s controller settings.' -ForegroundColor Yellow }
}
function Restore-Notes([string]$notes, [string]$key, [string]$buttonKey = 'HKCU:\Software\Microsoft\GameBar') {
    $n = Get-Item $notes
    foreach ($name in 'GamingHomeApp', 'StartupToGamingHome', 'LegacyGamepadXboxGuideButtonEnabled') {
        if ($name -like 'Legacy*') { $key = $buttonKey }
        if (-not (Test-Path $key)) { continue }
        $ours = $n.GetValue("$name.ours"); $before = $n.GetValue("$name.before")
        if ($null -eq $ours -or "$((Get-Item $key).GetValue($name))" -ne "$ours") { continue }
        if ($null -eq $before) { Remove-ItemProperty -Path $key -Name $name }
        else { Set-ItemProperty -Path $key -Name $name -Value $before -Type $n.GetValueKind("$name.before") }
    }
    Remove-Item -Path 'HKCU:\Software\XBwake' -Recurse -Force
}

function Test-Admin {
    ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-Adapter {
    Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue |
        Where-Object { $_.InstanceId -like "$HardwareId\*" } | Select-Object -First 1
}

function Get-AdapterService {
    $d = Get-Adapter
    if (-not $d) { return $null }
    (Get-PnpDeviceProperty -InstanceId $d.InstanceId -KeyName DEVPKEY_Device_Service -ErrorAction SilentlyContinue).Data
}

# Bound to the named driver AND started without a problem
function Test-AdapterOn([string]$Name) {
    $d = Get-Adapter
    $d -and $d.Status -eq 'OK' -and (Get-AdapterService) -eq $Name
}

function Wait-AdapterService([string]$Name, [int]$Seconds = 20) {
    $end = (Get-Date).AddSeconds($Seconds)
    do {
        if (Test-AdapterOn $Name) { return $true }
        Start-Sleep -Milliseconds 500
    } while ((Get-Date) -lt $end)
    $false
}

# Our driver packages, found by the marker text inside the installed copy of the INF
function Get-WakePackage {
    Get-ChildItem "$env:WINDIR\INF\oem*.inf" |
        Where-Object { Select-String -LiteralPath $_.FullName -SimpleMatch $Marker -Quiet } |
        ForEach-Object Name
}

function Get-WakeCertificate {
    Get-ChildItem Cert:\LocalMachine\Root, Cert:\LocalMachine\TrustedPublisher |
        Where-Object { $_.Subject -eq $CertSubject -and $_.Issuer -eq $CertSubject }
}

# The one version of Microsoft's driver this was written for (1.0.46.1), by fingerprint
function Test-Backup([string]$Dir = $BackupDir) {
    $want = @{
        'FW_ACC_00U.bin'  = '48084D9FA53B9BB04358F3BB127B7495DC8F7BB0B3CA1437BD24EF2B6EABDF66'
        'mt7612US.cat'    = '3C26F6347BEBC0BD288099C2ECFB3AB3B3C91A742D2DFA9AA4929C80F1CA6685'
        'mt7612US.sys'    = '60B181B9D487606C86118980560097459231987055F604646E531D147A76352D'
        'mt7612us_rl.inf' = 'B510C615F182038FE5A1D90F6014AE4EFAC3F9AFD25E0BCF30C805C808937523'
    }
    foreach ($n in $want.Keys) {
        $p = Join-Path $Dir $n
        if (-not (Test-Path $p) -or (Get-FileHash $p -Algorithm SHA256).Hash -ne $want[$n]) { return $false }
    }
    $true
}

# Signs the package with a throwaway key: the private key exists only in memory and is
# gone when this returns, so nothing else can ever be signed with this certificate.
function New-SignedPackage([string]$OutDir) {
    New-Item -ItemType Directory -Force $OutDir | Out-Null
    Get-ChildItem $OutDir -File -Filter 'xbox-wake-winusb.*' | Remove-Item -Force
    Copy-Item (Join-Path (Split-Path $PSScriptRoot) 'driver\xbox-wake-winusb.inf') $OutDir
    $cat = Join-Path $OutDir 'xbox-wake-winusb.cat'
    New-FileCatalog -Path (Join-Path $OutDir 'xbox-wake-winusb.inf') -CatalogFilePath $cat -CatalogVersion 2.0 | Out-Null

    $rsa = New-Object Security.Cryptography.RSACng 2048
    try {
        $req = New-Object Security.Cryptography.X509Certificates.CertificateRequest(
            $CertSubject, $rsa, [Security.Cryptography.HashAlgorithmName]::SHA256,
            [Security.Cryptography.RSASignaturePadding]::Pkcs1)
        $eku = New-Object Security.Cryptography.OidCollection
        [void]$eku.Add((New-Object Security.Cryptography.Oid '1.3.6.1.5.5.7.3.3'))     # code signing only
        $x = 'Security.Cryptography.X509Certificates.'
        $req.CertificateExtensions.Add((New-Object ($x + 'X509EnhancedKeyUsageExtension') $eku, $true))
        $req.CertificateExtensions.Add((New-Object ($x + 'X509KeyUsageExtension') 'DigitalSignature', $true))
        $req.CertificateExtensions.Add((New-Object ($x + 'X509BasicConstraintsExtension') $false, $false, 0, $true))
        $cert = $req.CreateSelfSigned([DateTimeOffset]::Now.AddDays(-1), [DateTimeOffset]::Now.AddYears(5))
        try {
            $s = Set-AuthenticodeSignature -FilePath $cat -Certificate $cert -HashAlgorithm SHA256
            if (-not $s.SignerCertificate -or $s.SignerCertificate.Thumbprint -ne $cert.Thumbprint) {
                throw "Signing failed: $($s.StatusMessage)"
            }
            $cer = Join-Path $OutDir 'xbox-wake-winusb.cer'
            [IO.File]::WriteAllBytes($cer, $cert.Export('Cert'))
            [pscustomobject]@{ Inf = Join-Path $OutDir 'xbox-wake-winusb.inf'; Cat = $cat; Cer = $cer; Thumbprint = $cert.Thumbprint }
        } finally { $cert.Dispose() }
    } finally { $rsa.Dispose() }
}

function Get-PowerInfo {
    if (-not ('XBwakePower' -as [type])) {
        Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class XBwakePower
{
    [DllImport("powrprof.dll")] [return: MarshalAs(UnmanagedType.U1)]
    static extern bool GetPwrCapabilities(byte[] caps);
    [DllImport("powrprof.dll")]
    static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);
    [DllImport("powrprof.dll")]
    static extern uint PowerReadACValueIndex(IntPtr root, IntPtr scheme, ref Guid sub, ref Guid setting, out uint value);
    [DllImport("kernel32.dll")]
    static extern IntPtr LocalFree(IntPtr p);

    // SYSTEM_POWER_CAPABILITIES: the sixth flag is S3
    public static bool HasS3()
    {
        var b = new byte[256];
        return GetPwrCapabilities(b) && b[5] != 0;
    }

    // 0 off, 1 on, 2 important ones only, -1 unknown
    public static int WakeTimers()
    {
        IntPtr s;
        if (PowerGetActiveScheme(IntPtr.Zero, out s) != 0) return -1;
        try
        {
            var sub = new Guid("238c9fa8-0aad-41ed-83f4-97be242c8f20");
            var set = new Guid("bd3b718a-0680-4d9d-8ab2-e1d2b4ac806d");
            uint v;
            return PowerReadACValueIndex(IntPtr.Zero, s, ref sub, ref set, out v) == 0 ? (int)v : -1;
        }
        finally { LocalFree(s); }
    }
}
"@
    }
    [pscustomobject]@{ S3 = [XBwakePower]::HasS3(); WakeTimers = [XBwakePower]::WakeTimers() }
}

# Read-only. Problems stop the installation, warnings don't.
function Get-Readiness {
    $problems = @(); $warnings = @()
    $power = Get-PowerInfo
    if ($env:PROCESSOR_ARCHITECTURE -ne 'AMD64') { $problems += 'XBwake needs 64-bit Windows on an Intel or AMD processor.' }
    if ([Environment]::OSVersion.Version.Build -lt 17763) { $problems += 'XBwake needs Windows 11, or Windows 10 version 1809 or newer.' }
    if (-not (Test-Path "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe")) { $problems += 'The C# compiler that is normally part of Windows was not found, so XBwake cannot be built here.' }
    if (-not $power.S3) { $problems += "This PC has no S3 sleep, so XBwake can't work on it. 'powercfg /a' lists the kinds of sleep it has." }
    $sac = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\CI\Policy' -ErrorAction SilentlyContinue).VerifiedAndReputablePolicyState
    if ($sac -eq 1) { $problems += "Smart App Control is on and would probably block XBwake, which has no commercial signature. Don't turn that protection off just for this." }
    if ($sac -eq 2) { $warnings += 'Smart App Control is in evaluation mode. If Windows turns it on later, it may block XBwake.' }
    if ($power.WakeTimers -ne 1) { $warnings += "Wake timers are not fully allowed in your power plan. 'Sleep now' should work, but the Xbox button won't wake the PC after a normal Windows sleep." }

    $service = Get-AdapterService
    $package = @(Get-WakePackage)
    $cert = @(Get-WakeCertificate)
    # An update may find the adapter stuck between two drivers. The new service repairs that.
    $update = $package.Count -eq 1 -and $cert.Count -ge 2 -and [bool](Get-Service XBwake -ErrorAction SilentlyContinue)
    if (-not (Get-Adapter)) { $problems += 'The slim Xbox Wireless Adapter (USB ID 045E:02FE) is not plugged in. The older, larger adapter is not supported.' }
    elseif ($service -ne 'mt7612US' -and -not $update) { $problems += "The adapter is not using Microsoft's driver (it uses '$service')." }
    $official = @(Select-String -Path "$env:WINDIR\INF\oem*.inf" -SimpleMatch 'mt7612US.cat' -List | ForEach-Object Path)
    if ($official.Count -eq 0) { $problems += "Microsoft's adapter driver is not installed. Plug the adapter in, run Windows Update and try again." }
    elseif ($official.Count -gt 1) { $problems += "More than one version of Microsoft's adapter driver is installed. XBwake doesn't know which one to use." }
    elseif (-not (Get-ChildItem "$env:WINDIR\System32\DriverStore\FileRepository" -Directory -Filter 'mt7612us_rl.inf_*' | Where-Object { Test-Backup $_.FullName })) {
        $problems += "This version of Microsoft's adapter driver is not supported. XBwake only knows version 1.0.46.1."
    }
    if ($package.Count -gt 1) { $problems += 'More than one XBwake driver is installed. Uninstall XBwake first.' }
    if (($package.Count -eq 1 -or (Get-Service XBwake -ErrorAction SilentlyContinue)) -and -not $update) {
        $problems += 'A different or incomplete version of XBwake is installed. Uninstall it first, then run this again.'
    }
    [pscustomobject]@{ Problems = $problems; Warnings = $warnings; Update = $update; Official = $official; Power = $power; Service = $service }
}

function Show-Readiness($r) {
    Write-Host "S3 sleep:           $(if ($r.Power.S3) { 'yes' } else { 'NO' })"
    Write-Host "Wake timers:        $(switch ($r.Power.WakeTimers) { 0 { 'off' } 1 { 'allowed' } 2 { 'important ones only' } default { 'unknown' } })"
    Write-Host "Adapter driver:     $(if ($r.Service) { $r.Service } else { 'adapter not found' })"
    Write-Host "Virtual controller: $(switch (Get-VirtualPad) { 'ready' { 'ready (ViGEmBus driver, used by Nano mode)' } 'stopped' { 'NOT RUNNING: restart the PC before you use Nano mode (ViGEmBus driver)' } 'removed' { 'REMOVED, restart the PC to finish that (ViGEmBus driver). Only needed for the Xbox Nano controller' } default { 'not installed (ViGEmBus driver). Only needed for the Xbox Nano controller' } })"
    foreach ($w in $r.Warnings) { Write-Host "NOTE:    $w" -ForegroundColor Yellow }
    foreach ($p in $r.Problems) { Write-Host "PROBLEM: $p" -ForegroundColor Red }
}

# Runs a script again as administrator, in its own window. Returns its exit code, or -1 if it was not allowed to start.
function Invoke-Elevated([string]$Script) {
    $ps = Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
    try {
        $p = Start-Process $ps -Verb RunAs -Wait -PassThru -WorkingDirectory $env:WINDIR -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$Script`" -Apply"
        $p.ExitCode
    } catch { Write-Host "Windows did not start it as administrator: $($_.Exception.Message)"; -1 }
}
