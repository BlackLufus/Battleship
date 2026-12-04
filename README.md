# Battleship

A WPF Battleship game targeting .NET 8. Build the solution on Windows with the .NET SDK installed.

## MQTT packages from GitHub

`Battleship.Core` uses `Mqtt.Client` version `1.0.0`, which also depends on `Mqtt.Core` version `1.0.0`. Both packages are built from [BlackLufus/mqtt](https://github.com/BlackLufus/mqtt) and published to GitHub Packages by its package workflow. The initial workflow publication must complete before a normal restore can download these versions.

The repository's `NuGet.Config` maps these two package IDs exclusively to `https://nuget.pkg.github.com/BlackLufus/index.json`. Other packages come from nuget.org. Package credentials are kept outside the repository.

Normal restores use the ignored `artifacts/github-packages` cache and disable inherited fallback package folders. This keeps older MQTT packages in the machine-wide cache from bypassing the GitHub source mapping.

GitHub Packages requires authentication for downloads. Create a GitHub personal access token (classic) with `read:packages` and access to the MQTT packages. If your account requires organization SSO, authorize the token for that organization. Run the following in PowerShell from the repository root:

```powershell
.\scripts\Restore-GitHubMqtt.ps1
```

Enter your GitHub username and use the token as the password in the secure credential prompt. The script reuses `NuGetPackageSourceCredentials_github` if already set; otherwise, credentials are available only to the restore process and its prior environment value is restored afterward. Do not put a token in `NuGet.Config`, scripts, or command-line arguments.

The script forces a restore with the repository's `NuGet.Config` without the HTTP cache, verifies that both resolved MQTT packages originate from the GitHub feed, then builds the solution in Release mode with `--no-restore`. It does not build the local MQTT checkout. If authentication fails with HTTP 401, check that the token is a classic PAT with `read:packages` and access to both packages.

## Local MQTT package bootstrap

Before the first GitHub publication, or when testing local MQTT changes, build real NuGet packages from the adjacent MQTT checkout and restore Battleship from them:

```powershell
.\scripts\Restore-LocalMqtt.ps1
dotnet build .\Battleship.sln --configuration Release --no-restore
```

The default MQTT checkout is `..\mqtt`, resolved relative to this repository rather than the current working directory. To use another checkout or package version:

```powershell
.\scripts\Restore-LocalMqtt.ps1 -MqttRepository 'C:\mqtt' -Version '1.0.0'
```

The requested version must match the `Mqtt.Client` version in `Battleship.Core\Battleship.Core.csproj`. The script packs both `Mqtt.Core` and `Mqtt.Client` into `artifacts\local-mqtt\<version>`, creates an ignored local `NuGet.Config` with the same package source mapping, and restores the complete solution using a fresh package cache under `artifacts\local-mqtt\packages`. A fresh cache ensures repeated builds of the same version use the newly packed files. It also creates normal build outputs in the MQTT checkout. It does not replace the package reference with a project reference.

Keep `--no-restore` on the following build so it uses this local package restore. Run `scripts\Restore-GitHubMqtt.ps1` when returning to the GitHub packages. All bootstrap artifacts are ignored by Git.

## GitHub Actions

### Build and tests

The **Tests** workflow runs on pushes, pull requests and manual starts. It restores
the GitHub packages, builds the full solution on Windows with .NET 8, and runs the
test project. TRX test results are attached to the workflow run, including failed
test runs. The release workflow reuses these same checks and cannot publish when
they fail.

For GitHub Packages access, grant `BlackLufus/Battleship` read access under
**Package settings > Manage Actions access** for both `Mqtt.Client` and `Mqtt.Core`.
The workflows then use their built-in `GITHUB_TOKEN` with `packages: read`.
Alternatively, add a repository Actions secret named `MQTT_PACKAGES_READ_TOKEN`
containing a classic PAT with `read:packages` and access to both packages. The
optional secret takes precedence over the built-in token. Fork pull requests do
not receive that secret; their package restore needs access through the built-in
token. The workflows use the regular `pull_request` event.

### Create an application release

After the workflow files have been merged into the default branch, open
**Actions > Create Battleship release > Run workflow**. Select the branch to
release and choose `version_type`:

| Selection | Example based on the highest stable tag `v1.2.3` |
| --- | --- |
| `major` | `v2.0.0` |
| `minor` | `v1.3.0` |
| `patch` | `v1.2.4` |
| `custom` | Enter a version in `version`, such as `1.4.0`, `v1.4.0` or `2.0.0-rc.1`. |

Leave `version` empty for automatic increments. Stable version tags with or
without the `v` prefix are considered; prerelease and build-metadata tags do not
advance the stable baseline. Without stable tags, the baseline is `0.0.0`, so the
first automatic patch is `v0.0.1`. For an initial `v1.0.0` release, select
`custom` and enter `1.0.0`.

The selected version is written into the published application's version
metadata. All new tags use the `v` prefix. Existing version tags are rejected and
never moved or overwritten; version components must fit the .NET assembly
version range (0 to 65534). Custom versions with a prerelease suffix, such as
`2.0.0-rc.1`, become GitHub prereleases.

After the tests pass, the workflow publishes the exact selected commit for
Windows x64, including its .NET runtime. It attaches
`Battleship-v<version>-win-x64.zip` and a matching `.sha256` checksum to a GitHub
release with generated release notes. Extract the complete ZIP and start
`Battleship.UI.exe`; no separate .NET installation is needed. The workflow first
uploads the files to a draft and publishes it only after the upload succeeds.
The tag is created atomically at the tested commit; an existing tag causes the
workflow to stop. If publication is interrupted, inspect the new tag and any
remaining draft before retrying with a new version or manually cleaning up the
incomplete release. The workflow never deletes tags or releases automatically.

Only the final release job receives `contents: write`. Builds and tests use read
permissions. This workflow creates application releases; the MQTT library's
package publication remains in the separate MQTT repository.
