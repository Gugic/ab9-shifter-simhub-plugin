# Run at the repository root with tags fetched. A CI build keeps its own suffix.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$LatestTag,
    [string]$Preview,
    [string]$RunNumber = $env:GITHUB_RUN_NUMBER
)
$ErrorActionPreference = 'Stop'
$project = 'src/AB9ActiveShifter/AB9ActiveShifter.csproj'
[xml]$xml = Get-Content -LiteralPath $project -Raw
$prefix = $xml.SelectSingleNode("/Project/PropertyGroup/VersionPrefix").InnerText
$numeric = '(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)'
if ($prefix -cnotmatch "^$numeric\z") { throw "Invalid VersionPrefix in $project. Use major.minor.patch." }
if ($LatestTag -cnotmatch "^v$numeric\z") { throw "Expected a published stable tag, got '$LatestTag'." }
$latest = [version]$LatestTag.Substring(1)
if ([version]$prefix -lt $latest) { throw "VersionPrefix $prefix is older than $LatestTag. Rebase and bump $project." }

if ($Preview) {
    if ($Preview -cnotmatch "^($numeric)-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*\z" -or
        [version]$Matches[1] -le $latest) {
        throw "Use a preview above $LatestTag such as 0.22.0-rc.1."
    }
    $version = $Preview
} elseif ([version]$prefix -eq $latest) {
    # v0.21.0 still had the development prefix 0.1.0. Ignore only the prefix line itself.
    git diff --quiet -I'^[[:space:]]*<VersionPrefix>[0-9.]*</VersionPrefix>[[:space:]]*$' "refs/tags/$LatestTag" HEAD -- `
        src build/refs Directory.Build.props Directory.Build.targets ':(exclude)build/refs/README.md'
    if ($LASTEXITCODE -eq 1) { throw "Plugin inputs changed since $LatestTag. Bump VersionPrefix in $project." }
    if ($LASTEXITCODE -ne 0) { throw "Cannot compare this build to $LatestTag." }
    "version=$prefix-ci.$RunNumber"
    'publish=false'
    return
} else {
    $version = $prefix
}

$tag = git tag --list "v$version"
if ($LASTEXITCODE -ne 0) { throw 'Could not check existing tags.' }
if ($tag) { throw "$tag already exists. Check its release before choosing another version." }
"version=$version"
'publish=true'
