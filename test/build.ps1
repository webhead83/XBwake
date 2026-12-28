# SPDX-License-Identifier: GPL-2.0-or-later
# Builds NanoTest.exe. Installs nothing.
$ErrorActionPreference = 'Stop'
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$repo = Split-Path $PSScriptRoot
. (Join-Path $repo 'scripts\common.ps1')
$out = Join-Path $PSScriptRoot 'bin'
New-Item -ItemType Directory -Force $out | Out-Null
$version = New-VersionFile $out
& $csc /nologo /optimize+ /warn:4 /platform:x64 /target:exe /main:NanoTestProgram /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.ServiceProcess.dll /r:System.Core.dll /r:System.Xml.dll "/out:$out\NanoTest.exe" "$repo\src\XBwake.cs" "$repo\src\Radio.cs" "$repo\src\Nano.cs" "$repo\src\VirtualPad.cs" "$repo\src\Watch.cs" "$repo\src\ConsoleMode.cs" "$repo\src\LockPicture.cs" "$repo\src\SteamHome.cs" "$repo\src\SteamGuide.cs" "$PSScriptRoot\NanoTest.cs" $version
if ($LASTEXITCODE) { throw "build failed ($LASTEXITCODE)" }
Write-Host "Built $out\NanoTest.exe"
