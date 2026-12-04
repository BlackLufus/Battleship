# Battleship

A WPF Battleship game targeting .NET 8. Build the solution on Windows with the .NET SDK installed.

## Verifying an online opponent

Online MQTT games use an ephemeral P-256 Elliptic-Curve Diffie-Hellman exchange
(ECDHE). HKDF-SHA256 binds the keys to the protocol version, session, join request,
both client identities and both public keys. Separate AES-256-GCM keys protect
each traffic direction; authenticated sequence numbers reject replayed messages.
Both clients prove possession of the session secret before exchanging game data.

When joining a game, both players see a security code containing eight groups of
eight hexadecimal characters. Compare the **entire code** by phone or in person,
using a channel independent of the MQTT broker and this game. Choose **Yes** on
both devices only when the codes match. A mismatch, refusal, cancellation or
timeout prevents game traffic. The code is displayed locally and is not sent to
the broker by the handshake.

Diffie-Hellman alone does not authenticate the other player. Protection against
an active man-in-the-middle depends on correctly comparing and confirming the
code over that independent channel. The broker still sees discovery information
and traffic metadata and can interrupt availability.

Both players need this protocol version (`battelship/lobby/v3`); older online
clients do not interoperate. The local TCP mode and legacy password-based
`MQTTService` are separate transports and do not use this exchange.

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
