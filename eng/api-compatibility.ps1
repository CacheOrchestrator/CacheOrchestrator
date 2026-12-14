#requires -Version 7.0

# CacheOrchestrator packages ship together. Use the published meta package as
# the release index, including older maintenance lines and re-runs of a tag.
function Get-PublishedApiBaseline(
    [string] $Candidate,
    [scriptblock] $ReadPage = { param($Uri) Invoke-RestMethod -Uri $Uri -TimeoutSec 60 }
) {
    if ($Candidate -notmatch '^(\d+\.\d+\.\d+)(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?$') {
        throw "Unexpected candidate version: $Candidate"
    }
    $target = [version] $Matches[1]
    if ($target.Minor -eq 0 -and $target.Build -eq 0) { return }

    $index = & $ReadPage 'https://api.nuget.org/v3/registration5-gz-semver2/cacheorchestrator/index.json'
    $latest = $null
    foreach ($page in $index.items) {
        if (-not $page.PSObject.Properties['items']) {
            $page = & $ReadPage $page.'@id'
        }
        foreach ($entry in $page.items) {
            $release = $entry.catalogEntry
            if (-not $release.listed -or $release.version -notmatch '^\d+\.\d+\.\d+$') { continue }
            $version = [version] $release.version
            if ($version.Major -eq $target.Major -and $version -lt $target -and $version -gt $latest) {
                $latest = $version
            }
        }
    }
    if (-not $latest) { throw "No earlier stable CacheOrchestrator release on NuGet.org for $Candidate." }
    return $latest.ToString()
}

function Get-ApiBaselinePackages([string] $Version, [string[]] $Candidates) {
    $manifest = git show "v${Version}:eng/ReleaseProjects.props"
    if ($LASTEXITCODE -ne 0) { throw "Missing inventory for v$Version. Fetch the release tags and full history." }
    [xml] $inventory = $manifest -join "`n"
    $previous = $inventory.Project.PropertyGroup.ReleasePackageNames.Split(';', [StringSplitOptions]::RemoveEmptyEntries)
    if ($previous -notcontains 'CacheOrchestrator') { throw "Invalid package inventory for v$Version." }
    foreach ($id in $previous) {
        if ($id -notin $Candidates) { throw "Published package $id from $Version is missing from this release." }
    }
    return $previous
}

function Restore-ApiBaseline([string] $Version, [string[]] $Names, [string] $Artifacts) {
    # Keep baseline packages out of the publish directory and the consumer cache.
    $directory = Join-Path $Artifacts 'api-baseline'
    New-Item -ItemType Directory -Force $directory | Out-Null
    $project = Join-Path $directory 'Baseline.csproj'
    @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
  <ItemGroup><PackageDownload Include="$($Names -join ';')" Version="[$Version]" /></ItemGroup>
</Project>
"@ | Set-Content $project
    Invoke-DotNet "$Artifacts/api-restore.log" @('restore', $project, '--source', 'https://api.nuget.org/v3/index.json',
        '--packages', "$directory/cache", '-p:ImportDirectoryBuildProps=false', '-p:NuGetAudit=false') | Out-Host
    $paths = @{}
    foreach ($name in $Names) {
        $id = $name.ToLowerInvariant()
        $path = "$directory/cache/$id/$Version/$id.$Version.nupkg"
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing API baseline: $path" }
        $paths[$name] = $path
    }
    return $paths
}
