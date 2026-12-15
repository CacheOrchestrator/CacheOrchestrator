#requires -Version 7.0
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/api-compatibility.ps1"

# Exercise inline and paged NuGet registration responses offline.
$readPage = {
    param([string] $Uri)
    if ($Uri -eq 'page-2') {
        return [pscustomobject]@{ items = @(
            @{ catalogEntry = @{ version = '3.2.10'; listed = $true } }
            @{ catalogEntry = @{ version = '3.2.9'; listed = $true } }
            @{ catalogEntry = @{ version = '3.2.11'; listed = $false } }
        ) }
    }
    $entries = foreach ($version in '2.9.0', '3.0.0', '3.3.0-rc.1', '3.3.0', '4.0.0') {
        @{ catalogEntry = @{ version = $version; listed = $true } }
    }
    return [pscustomobject]@{ items = @(
        [pscustomobject]@{ items = $entries }
        [pscustomobject]@{ '@id' = 'page-2' }
    ) }
}

foreach ($case in @(
    @{ Candidate = '3.0.1'; Expected = '3.0.0' }
    @{ Candidate = '3.2.10'; Expected = '3.2.9' }
    @{ Candidate = '3.3.0'; Expected = '3.2.10' }
    @{ Candidate = '3.3.0-rc.0.81'; Expected = '3.2.10' }
    @{ Candidate = '3.3.1'; Expected = '3.3.0' }
    @{ Candidate = '4.0.0'; Expected = $null }
)) {
    $actual = Get-PublishedApiBaseline $case.Candidate $readPage
    if ($actual -ne $case.Expected) { throw "Unexpected baseline for $($case.Candidate): $actual" }
}

try {
    Get-PublishedApiBaseline '5.1.0' $readPage
    throw 'Missing stable baseline was accepted.'
} catch {
    if ($_.Exception.Message -notlike 'No earlier stable*') { throw }
}
Write-Output 'API baseline selection checks passed.'
