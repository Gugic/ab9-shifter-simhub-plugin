# Run from the repository root after the Release build and tests.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Version)
$ErrorActionPreference = 'Stop'
$dll = Get-Item 'src/AB9ActiveShifter/bin/Release/AB9ActiveShifter.dll'
$expected = ($Version -split '-')[0] + '.0'
if ($dll.VersionInfo.FileVersion -ne $expected -or
    ($dll.VersionInfo.ProductVersion -split '\+')[0] -cne $Version) {
    throw "Expected $Version, got $($dll.VersionInfo.FileVersion) / $($dll.VersionInfo.ProductVersion)."
}
$stage = 'artifacts/package'
$out = 'artifacts/release'
New-Item -ItemType Directory -Path $stage, $out | Out-Null
Copy-Item -LiteralPath $dll.FullName -Destination $stage
Copy-Item -LiteralPath $dll.FullName -Destination $out
$pdb = [IO.Path]::ChangeExtension($dll.FullName, 'pdb')
if (Test-Path $pdb) { Copy-Item -LiteralPath $pdb -Destination $stage }
Copy-Item README.md, LICENSE, NOTICE.md, DEVELOPMENT.md, AGENTS.md $stage
Copy-Item docs $stage -Recurse
Compress-Archive -Path "$stage/*" -DestinationPath "$out/AB9ActiveShifter-$Version.zip"
# The verifier runs on Linux. Write LF even when packaging on Windows.
$hashes = Get-ChildItem $out -File | Sort-Object Name | ForEach-Object {
    "$((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant())  $($_.Name)"
}
Set-Content -LiteralPath "$out/SHA256SUMS" -Value (($hashes -join "`n") + "`n") -NoNewline -Encoding utf8NoBOM
