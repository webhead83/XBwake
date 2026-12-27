# SPDX-License-Identifier: GPL-2.0-or-later
# For maintainers: makes the ZIP for a GitHub release in the dist folder. Uploads nothing, installs nothing.
#   .\scripts\release.ps1                  next build of the same version
#   .\scripts\release.ps1 -Version 0.9.1   next build, with a new version number
# The build number always goes up by one and is never used twice. CHANGELOG.md needs an entry for it first.
#   -Preview  only check, change nothing
param([string]$Version, [switch]$Preview)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')
$repo = Split-Path $PSScriptRoot
$old = Get-SourceVersion
if (-not $Version) { $Version = $old.ToString(3) }
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw 'Give the version as three numbers, such as 0.9.1.' }
if ([version]$Version -lt [version]$old.ToString(3)) { throw "$Version is older than $($old.ToString(3))." }
$now = [version]"$Version.$($old.Revision + 1)"
$name = Format-Version $now
if (-not (Select-String -LiteralPath (Join-Path $repo 'CHANGELOG.md') -SimpleMatch "## $name" -Quiet)) { throw "CHANGELOG.md has no '## $name' yet. Write that first." }

if (-not (Get-Repository)) { $m = 'The REPOSITORY file is empty. Put owner/name of the GitHub project in it, or the update check cannot work.'; if ($Preview) { Write-Host "NOTE: $m" -ForegroundColor Yellow } else { throw $m } }

# Only what git would keep
$skip = '^(\.git|bin|logs|dist|test\\bin|test\\logs)\\'
$list = @(Get-ChildItem $repo -Recurse -File -Force | ForEach-Object { $_.FullName.Substring($repo.Length + 1) } | Where-Object { $_ -notmatch $skip })

# Nothing of the maintainer's PC, and nothing of Microsoft's, may end up in public
$bad = @($list | Where-Object { $_ -match '\.(sys|cat|cer|pfx|bin|log|etl|exe|dll)$|adapter-address|nano-controllers|CLAUDE\.md' })
$words = @($env:USERNAME, $env:COMPUTERNAME, 'C:\Users\') | Where-Object { $_.Length -gt 2 } | ForEach-Object { [regex]::Escape($_) }
foreach ($f in $list) {
    foreach ($m in Select-String -LiteralPath (Join-Path $repo $f) -Pattern "(?i)\b($($words[0..1] -join '|'))\b|$($words[2])|[\w.+-]+@[\w-]+\.(com|net|org)\b") {
        # The licence text and this script name such things themselves
        if ($f -notin 'LICENSE', 'scripts\release.ps1') { $bad += "${f}:$($m.LineNumber) $($m.Line.Trim())" }
    }
}
if ($bad) { $bad | ForEach-Object { Write-Host "PRIVATE? $_" -ForegroundColor Red }; throw 'Nothing was made. Look at the lines above first.' }

if ($Preview) { $list | Sort-Object; Write-Host "Preview only: $name would hold these $($list.Count) files."; exit 0 }
[IO.File]::WriteAllText((Join-Path $repo 'VERSION'), "$now`r`n")
& (Join-Path $PSScriptRoot 'build.ps1')
& (Join-Path $repo 'test\build.ps1')
Write-Host 'Running the self-tests, about a minute...'
$t = @((Start-Process (Join-Path $repo 'bin\XBwake.exe') 'check' -PassThru -WindowStyle Hidden), (Start-Process (Join-Path $repo 'test\bin\NanoTest.exe') 'selftest' -PassThru -WindowStyle Hidden))
foreach ($p in $t) { $null = $p.Handle }
$t | Wait-Process -Timeout 180
if ($t | Where-Object ExitCode -ne 0) { [IO.File]::WriteAllText((Join-Path $repo 'VERSION'), "$old`r`n"); throw 'A self-test failed. Its log is in bin\logs or test\bin\logs.' }

$dist = Join-Path $repo 'dist'
New-Item -ItemType Directory -Force $dist | Out-Null
$zip = Join-Path $dist "XBwake-$Version-build$($now.Revision).zip"
if (Test-Path $zip) { throw "$zip already exists." }
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$z = [IO.Compression.ZipFile]::Open($zip, 'Create')
try {
    foreach ($f in $list) { [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($z, (Join-Path $repo $f), "XBwake-$Version-build$($now.Revision)/" + $f.Replace('\', '/')) }
} finally { $z.Dispose() }
Write-Host "Made $zip, $($list.Count) files" -ForegroundColor Green
Write-Host "Tag:     v$Version-build$($now.Revision)"
Write-Host "SHA-256: $((Get-FileHash $zip -Algorithm SHA256).Hash)"
