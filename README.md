<p align="center">
  <img src="docs/assets/crimson-banner.svg" width="960" alt="Crimson">
</p>

<p align="center">
  A fast, lightweight, multi-store game launcher. One library, one downloads queue, every store.
</p>

<p align="center">
  <a href="https://github.com/Foxtrot47/Crimson/actions/workflows/dotnet-winui3.yml"><img src="https://github.com/Foxtrot47/Crimson/actions/workflows/dotnet-winui3.yml/badge.svg" alt="CI status"></a>
  <a href="LICENSE.txt"><img src="https://img.shields.io/badge/license-GPL--3.0--or--later-bc1237" alt="GPL-3.0-or-later license"></a>
</p>

> [!IMPORTANT]
> Crimson is an independent, open-source project. It is not affiliated with, authorized by, or endorsed by Epic Games, Inc., Ubisoft Entertainment, or any other store operator.

## Supported stores

| Store | Status |
| --- | --- |
| Epic Games Store | Supported |
| Ubisoft Connect | Supported |
| EA app | Experimental; [setup and title compatibility](docs/EA_INTEGRATION.md) |

Connect any combination of accounts in **Settings → Accounts**. Their games appear together in one library. The official launchers, including EA Desktop, do not need to be installed or running.

## Features

- Combined library with artwork, plus search across stores.
- Install, update, verify, repair, move, and uninstall games.
- Pause, resume, or cancel downloads in one queue.
- Cloud save sync with conflict resolution.
- Import existing installs and create Start menu or desktop shortcuts.
- Browse and buy from each store without leaving Crimson.
- Portable builds update themselves from Settings, with checksum verification.

Ubisoft has no public store search, so its games appear in library search only. See the [Ubisoft notes](docs/UBISOFT_INTEGRATION.md).

EA adds native sign-in, an owned library, DiP installation and an embedded store. Standalone launch
is set up for Battle for Neighborville, Medal of Honor: Pacific Assault, Battlefield 3's campaign, Battlefield 4, Battlefield: Bad Company 2, Unravel Two, and Need for Speed Payback and Rivals.
Most other EA games can be tried, but are untested and can't sign in online. Cross-store search is not implemented. See the [EA notes](docs/EA_INTEGRATION.md).

## Screenshots

| Library | Game page | Downloads |
| --- | --- | --- |
| ![Library](docs/assets/library.png) | ![Game page](docs/assets/game.png) | ![Downloads](docs/assets/downloads.png) |

## Install

Requires 64-bit Windows 10 1809 or later and the [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/#download-section), which most systems already have. Linux is not supported yet.

Download `Crimson-X.Y.Z-win-x64.zip` from [Releases](https://github.com/Foxtrot47/Crimson/releases), extract it, and run `Crimson.exe`. An unsigned MSIX is also attached; see [Installing and releasing Crimson](docs/RELEASING.md).

Crimson is under active development. Expect changes between pre-release versions.

## Data and credentials

Data lives in `%LOCALAPPDATA%\Crimson`, with each store kept separately. Stored sessions and credentials are encrypted with Windows DPAPI. Use **Settings → Open Logs Directory** to find logs.

Some Ubisoft games need registry entries or prerequisites. Crimson shows the changes and asks for administrator approval once.

## Build from source

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and Visual Studio 2022 with **.NET desktop development** and **Windows App SDK C# templates**.

Windows builds embed EA's application credentials from a Git-ignored build input.
Provision that input before building; see [EA build provisioning](docs/EA_INTEGRATION.md#build-provisioning).
Without access to it, add `-p:EaClientCredentialsPath=..\Crimson.Tests\Ea\SyntheticClient.json` to the `dotnet build` command: everything except EA sign-in works.
End users do not need this file or any EA Desktop installation.

```powershell
dotnet restore Crimson.sln -r win-x64 -p:Platform=x64
dotnet build Crimson.WinUI/Crimson.WinUI.csproj -c Debug -r win-x64 -p:Platform=x64
dotnet test Crimson.Core.Tests/Crimson.Core.Tests.csproj -c Release
dotnet test Crimson.Tests/Crimson.Tests.csproj -c Debug -p:Platform=x64
```

## Layout

- `Crimson.Core`: portable models, store provider contracts, and services
- `Crimson.WinUI`: Windows frontend and platform adapters
- `Crimson.Core.Tests`, `Crimson.Tests`: portable and Windows tests
- `scripts`: packaging and release tools

To add a store, see the [provider guide](docs/LAUNCHER_PROVIDERS.md).

## License

[GPL-3.0-or-later](LICENSE.txt). Source for each release is at its matching `X.Y.Z` tag.
