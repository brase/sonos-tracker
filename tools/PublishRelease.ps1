# Creates and verifies a local, framework-dependent Windows x64 package.
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT' -or -not [Environment]::Is64BitProcess) {
    throw 'Run this script in 64-bit PowerShell on Windows.'
}
$repo = Split-Path $PSScriptRoot -Parent
$project = Join-Path $repo 'src/SonosTrack/SonosTrack.fsproj'
$version = ([xml](Get-Content -LiteralPath $project -Raw)).Project.PropertyGroup.Version
$packageName = "sonos-track-$version-win-x64"
# A new directory prevents stale files and preserves previous builds.
$releaseRoot = Join-Path $repo ('artifacts/release-' + [Guid]::NewGuid().ToString('N'))
$publishDir = Join-Path $releaseRoot $packageName
$checkDir = Join-Path $releaseRoot 'check'
$null = New-Item -ItemType Directory -Path $checkDir -Force

Push-Location $repo
try {
    & dotnet publish $project -c Release -r win-x64 --self-contained false -o $publishDir
    if ($LASTEXITCODE -ne 0) { throw "Publish failed: $LASTEXITCODE" }
} finally { Pop-Location }

Copy-Item -LiteralPath (Join-Path $repo 'README.md') -Destination $publishDir
Copy-Item -LiteralPath (Join-Path $repo 'ACCEPTANCE.md') -Destination $publishDir
$archive = Join-Path $releaseRoot "$packageName.zip"
Compress-Archive -LiteralPath $publishDir -DestinationPath $archive
Expand-Archive -LiteralPath $archive -DestinationPath $checkDir
$executable = Join-Path $checkDir "$packageName/sonos-track.exe"

# Invoke the extracted package from outside the checkout, without network access.
Push-Location ([IO.Path]::GetTempPath())
try {
    $help = & $executable --help
    if ($LASTEXITCODE -ne 0 -or ($help -join "`n") -notmatch '--interface') {
        throw 'Extracted package help check failed.'
    }
    $invalid = Start-Process -FilePath $executable -ArgumentList '--invalid-option' -Wait -PassThru `
        -WindowStyle Hidden -WorkingDirectory ([IO.Path]::GetTempPath()) `
        -RedirectStandardError (Join-Path $checkDir 'invalid-argument.stderr.txt')
    if ($invalid.ExitCode -ne 2) { throw 'Invalid arguments must return exit code 2.' }
} finally { Pop-Location }

$hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -LiteralPath "$archive.sha256" -Value "$hash  $packageName.zip" -Encoding ascii
Write-Output "Package: $archive"
Write-Output "SHA256:  $hash"
Write-Output 'Verified extracted package: --help = 0, invalid arguments = 2.'
