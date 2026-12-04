[CmdletBinding()]
param(
    [string]$MqttRepository = '..\mqtt',
    [string]$Version = '1.0.0'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Keep the version safe for use as a directory name and a NuGet package version.
$versionPattern = '\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-(?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*)(?:\.(?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*))*)?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z'
if ($Version -cnotmatch $versionPattern) {
    throw 'Version must be a semantic version such as 1.0.0 or 1.0.1-preview.1.'
}

$repositoryRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if ([System.IO.Path]::IsPathRooted($MqttRepository)) {
    $mqttRoot = [System.IO.Path]::GetFullPath($MqttRepository)
}
else {
    $mqttRoot = [System.IO.Path]::GetFullPath((Join-Path $repositoryRoot $MqttRepository))
}

$mqttProjects = @(
    (Join-Path $mqttRoot 'Mqtt.Core\Mqtt.Core.csproj'),
    (Join-Path $mqttRoot 'Mqtt.Client\Mqtt.Client.csproj')
)
foreach ($project in $mqttProjects) {
    if (-not (Test-Path -LiteralPath $project -PathType Leaf)) {
        throw "MQTT project not found: $project"
    }
}

$artifactRoot = Join-Path $repositoryRoot 'artifacts\local-mqtt'
$packageOutput = Join-Path $artifactRoot $Version
# Use a fresh cache so rebuilding the same version cannot reuse an older package.
$packageCache = Join-Path (Join-Path $artifactRoot 'packages') ([Guid]::NewGuid().ToString('N'))
$localConfigPath = Join-Path $packageOutput 'NuGet.Config'
New-Item -ItemType Directory -Path $packageOutput -Force | Out-Null

foreach ($project in $mqttProjects) {
    & dotnet pack $project --configuration Release --output $packageOutput "-p:Version=$Version" "-p:PackageVersion=$Version"
    if ($LASTEXITCODE -ne 0) {
        throw "Packing $project failed with exit code $LASTEXITCODE."
    }
}

# Reuse the repository's source mapping while redirecting only the MQTT source.
[xml]$localConfig = Get-Content -LiteralPath (Join-Path $repositoryRoot 'NuGet.Config') -Raw
$mqttSource = $localConfig.SelectSingleNode('/configuration/packageSources/add[@key="github"]')
if ($null -eq $mqttSource) {
    throw 'The repository NuGet.Config must contain the github package source.'
}
$mqttSource.SetAttribute('value', $packageOutput)
$localConfig.Save($localConfigPath)

& dotnet restore (Join-Path $repositoryRoot 'Battleship.sln') --configfile $localConfigPath --packages $packageCache
if ($LASTEXITCODE -ne 0) {
    throw "Restoring Battleship failed with exit code $LASTEXITCODE."
}

Write-Host "Restored Battleship using MQTT packages $Version from $packageOutput."
Write-Host "Build with: dotnet build `"$(Join-Path $repositoryRoot 'Battleship.sln')`" --configuration Release --no-restore"
