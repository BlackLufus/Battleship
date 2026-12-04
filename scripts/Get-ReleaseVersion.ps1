[CmdletBinding()]
param(
    [ValidateSet('major', 'minor', 'patch', 'custom')]
    [string]$Bump = 'patch',
    [string]$Version = '',
    [string[]]$ExistingTags
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$stablePattern = '\A(?<major>0|[1-9][0-9]*)\.(?<minor>0|[1-9][0-9]*)\.(?<patch>0|[1-9][0-9]*)\z'
$versionPattern = '\A(?<major>0|[1-9][0-9]*)\.(?<minor>0|[1-9][0-9]*)\.(?<patch>0|[1-9][0-9]*)(?:-(?<prerelease>(?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*)(?:\.(?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*))*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z'

function Get-NumericVersion([System.Text.RegularExpressions.Match]$VersionMatch) {
    $parts = foreach ($name in @('major', 'minor', 'patch')) {
        [long]$part = 0
        if (-not [long]::TryParse($VersionMatch.Groups[$name].Value, [ref]$part) -or $part -gt 65534) {
            throw 'Each version component must be between 0 and 65534 for the .NET assembly version.'
        }
        [int]$part
    }
    return [version]::new($parts[0], $parts[1], $parts[2])
}

if ($Bump -eq 'custom') {
    if ([string]::IsNullOrWhiteSpace($Version)) {
        throw 'A custom version is required when the release type is custom.'
    }
    if ($Version.StartsWith('v', [StringComparison]::Ordinal)) {
        $Version = $Version.Substring(1)
    }
    $versionMatch = [regex]::Match($Version, $versionPattern)
    if (-not $versionMatch.Success) {
        throw 'Use a semantic version such as 1.2.3, v1.2.3, or 1.2.3-rc.1.'
    }
    $null = Get-NumericVersion $versionMatch
}
elseif (-not [string]::IsNullOrWhiteSpace($Version)) {
    throw 'Set the release type to custom when supplying an explicit version.'
}

if (-not $PSBoundParameters.ContainsKey('ExistingTags')) {
    $repositoryRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
    $ExistingTags = @(& git -C $repositoryRoot tag --list)
    if ($LASTEXITCODE -ne 0) {
        throw "Reading Git tags failed with exit code $LASTEXITCODE."
    }
}

if ($Bump -ne 'custom') {
    $baseVersion = [version]'0.0.0'
    foreach ($existingTag in $ExistingTags) {
        if ([string]::IsNullOrEmpty($existingTag)) { continue }
        $candidate = $existingTag
        if ($candidate.StartsWith('v', [StringComparison]::Ordinal)) {
            $candidate = $candidate.Substring(1)
        }
        # Prereleases and build-metadata tags do not advance the stable baseline.
        $stableMatch = [regex]::Match($candidate, $stablePattern)
        if ($stableMatch.Success) {
            $numericVersion = Get-NumericVersion $stableMatch
            if ($numericVersion -gt $baseVersion) {
                $baseVersion = $numericVersion
            }
        }
    }
    $major = $baseVersion.Major
    $minor = $baseVersion.Minor
    $patch = $baseVersion.Build
    switch ($Bump) {
        'major' { $major++; $minor = 0; $patch = 0 }
        'minor' { $minor++; $patch = 0 }
        'patch' { $patch++ }
    }
    if ($major -gt 65534 -or $minor -gt 65534 -or $patch -gt 65534) {
        throw 'The next version exceeds the .NET assembly version limit of 65534 per component.'
    }
    $Version = "$major.$minor.$patch"
    $versionMatch = [regex]::Match($Version, $versionPattern)
}

foreach ($existingTag in $ExistingTags) {
    if ([string]::Equals($existingTag, $Version, [StringComparison]::Ordinal) -or
        [string]::Equals($existingTag, "v$Version", [StringComparison]::Ordinal)) {
        throw "Release version $Version already has a Git tag. Choose a new version."
    }
}

[pscustomobject]@{
    Version = $Version
    Tag = "v$Version"
    IsPrerelease = $versionMatch.Groups['prerelease'].Success
}
