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
    & $csc @extra /nologo /optimize+ /warn:4 /platform:x64 /target:winexe /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.ServiceProcess.dll /r:System.Core.dll /r:System.Xml.dll "/out:$out\XBwake.exe" "$src\XBwake.cs" "$src\Radio.cs" "$src\Nano.cs" "$src\VirtualPad.cs" "$src\Watch.cs" $version
    if ($LASTEXITCODE) { throw "build failed ($LASTEXITCODE)" }
    if (-not $extra) { Start-Process "$out\XBwake.exe" -ArgumentList 'icon', "`"$icon`"" -Wait }
}
Write-Host "Built XBwake $(Format-Version (Get-SourceVersion)): $out\XBwake.exe"
