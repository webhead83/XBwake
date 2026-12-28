# SPDX-License-Identifier: GPL-2.0-or-later
# Builds XBwake.exe from src with the C# compiler that is part of Windows. Installs nothing.
$ErrorActionPreference = 'Stop'
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { throw 'The C# compiler that comes with Windows was not found.' }
. (Join-Path $PSScriptRoot 'common.ps1')
$repo = Split-Path $PSScriptRoot
$src = Join-Path $repo 'src'
$out = Join-Path $repo 'bin'
New-Item -ItemType Directory -Force $out | Out-Null
$version = New-VersionFile $out
# Built twice: the program draws its own icon, which the second build then includes
$icon = Join-Path $out 'XBwake.ico'
foreach ($extra in @(), @("/win32icon:$icon")) {
    & $csc @extra /nologo /optimize+ /warn:4 /platform:x64 /target:winexe /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.ServiceProcess.dll /r:System.Core.dll /r:System.Xml.dll "/out:$out\XBwake.exe" "$src\XBwake.cs" "$src\Radio.cs" "$src\Nano.cs" "$src\VirtualPad.cs" "$src\Watch.cs" "$src\ConsoleMode.cs" "$src\LockPicture.cs" "$src\SteamHome.cs" "$src\SteamGuide.cs" $version
    if ($LASTEXITCODE) { throw "build failed ($LASTEXITCODE)" }
    if (-not $extra) { Start-Process "$out\XBwake.exe" -ArgumentList 'icon', "`"$icon`"" -Wait }
}
# The home app for Steam, in a folder that is complete enough to be registered with Windows
$homeDir = Join-Path $out 'home'
New-Item -ItemType Directory -Force (Join-Path $homeDir 'Public') | Out-Null
Copy-Item "$repo\home\AppxManifest.xml", "$repo\home\CustomCapability.SCCD" $homeDir -Force
Copy-Item "$repo\home\Public\about.txt" (Join-Path $homeDir 'Public') -Force
foreach ($s in 44, 50, 150) { Start-Process "$out\XBwake.exe" -ArgumentList 'logo', "`"$homeDir\logo$s.png`"", $s -Wait }
& $csc "/win32icon:$icon" /nologo /optimize+ /warn:4 /platform:x64 /target:winexe /r:System.Windows.Forms.dll /r:System.Drawing.dll "/out:$homeDir\XBwakeHome.exe" "$repo\home\HomeMain.cs" "$src\SteamHome.cs" $version
if ($LASTEXITCODE) { throw "building the Steam home app failed ($LASTEXITCODE)" }
Write-Host "Built XBwake $(Format-Version (Get-SourceVersion)): $out\XBwake.exe"
