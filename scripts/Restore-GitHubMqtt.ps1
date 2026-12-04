[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repositoryRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$solution = Join-Path $repositoryRoot 'Battleship.sln'
$configPath = Join-Path $repositoryRoot 'NuGet.Config'
$githubSource = 'https://nuget.pkg.github.com/BlackLufus/index.json'
$credentialName = 'NuGetPackageSourceCredentials_github'
$previousCredentials = [Environment]::GetEnvironmentVariable($credentialName, 'Process')
$credential = $null

try {
    if ([string]::IsNullOrWhiteSpace($previousCredentials)) {
        $credential = Get-Credential -UserName 'BlackLufus' -Message 'Enter a GitHub classic PAT with read:packages as the password.'
        if ($null -eq $credential) {
            throw 'GitHub authentication was cancelled.'
        }
        $credentials = "Username=$($credential.UserName);Password=$($credential.GetNetworkCredential().Password);ValidAuthenticationTypes=Basic"
        [Environment]::SetEnvironmentVariable($credentialName, $credentials, 'Process')
    }

    & dotnet restore $solution --configfile $configPath --no-http-cache --force
    if ($LASTEXITCODE -ne 0) {
        throw "Restoring GitHub packages failed with exit code $LASTEXITCODE."
    }
}
finally {
    # Keep credentials scoped to restore and preserve an existing caller value.
    [Environment]::SetEnvironmentVariable($credentialName, $previousCredentials, 'Process')
    if ($null -ne $credential) {
        $credential.Password.Dispose()
    }
    $credentials = $null
}

# Verify the resolved package files before building from the restored assets.
$assetsPath = Join-Path $repositoryRoot 'Battleship.Core\obj\project.assets.json'
$assets = Get-Content -LiteralPath $assetsPath -Raw | ConvertFrom-Json
foreach ($packageId in @('Mqtt.Client', 'Mqtt.Core')) {
    $libraries = @($assets.libraries.PSObject.Properties | Where-Object { $_.Name -like "$packageId/*" })
    if ($libraries.Count -ne 1 -or $libraries[0].Value.type -ne 'package') {
        throw "Expected exactly one resolved NuGet package for $packageId."
    }
    $library = $libraries[0]
    $metadataPaths = @(
        foreach ($folder in $assets.packageFolders.PSObject.Properties.Name) {
            $metadataPath = Join-Path (Join-Path $folder $library.Value.path) '.nupkg.metadata'
            if (Test-Path -LiteralPath $metadataPath -PathType Leaf) { $metadataPath }
        }
    )
    if ($metadataPaths.Count -ne 1) {
        throw "Could not identify the restored package metadata for $($library.Name)."
    }
    $metadata = Get-Content -LiteralPath $metadataPaths[0] -Raw | ConvertFrom-Json
    if (-not [string]::Equals($metadata.source.TrimEnd('/'), $githubSource, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Package $($library.Name) was not restored from the MQTT GitHub feed."
    }
    Write-Host "Verified GitHub package: $($library.Name)"
}

& dotnet build $solution --configuration Release --no-restore
if ($LASTEXITCODE -ne 0) {
    throw "Building Battleship failed with exit code $LASTEXITCODE."
}
