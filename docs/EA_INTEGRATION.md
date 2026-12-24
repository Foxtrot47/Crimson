# EA app integration

Crimson registers an experimental, native C# EA provider alongside Epic and Ubisoft.
Accounts stay independent, and owned base games appear in the combined library with
qualified IDs such as `ea:Origin.OFR.50.0004343`. No Python installation is required.

The implementation follows the GPL-3.0 reference
[Foxtrot47/EA-Desktop-RE](https://github.com/Foxtrot47/EA-Desktop-RE), inspected locally at
`48af44054fcecc4afd1ccccc70beded1c9784041`. Protocol and compatibility references are its
`standalone_launcher` modules and `docs/status.md`. Crimson remains GPL-3.0-or-later.
No proprietary EA executable, account data or game license is distributed with Crimson.
Application-only OAuth credentials and signing keys are embedded from a private build
input; their values are not stored in source control.

## Account setup

1. Open **Settings > Accounts > EA app > Connect**.
2. Sign in directly on EA's hosted page. EA handles passwords, MFA and account recovery.

**EA Desktop is not required**, even for first-time setup. There is no executable
picker, installed-build check or per-user application bootstrap. Interactive
authentication uses Crimson's bundled application credentials, PKCE S256, a fresh
state value, machine signing and the registered `qrc:` callback.

Native access and refresh tokens are stored separately from the provider's isolated
WebView2 profile. The store browser shares the sign-in profile but may still require
EA's own web sign-in. Disconnecting removes the native session; the store clears
cookies/storage before subsequent disconnected browsing. Transient refresh failures
preserve saved credentials; rejected refresh credentials require reconnecting.

## Library and installation

The provider pages through active legacy entitlements, batches catalog queries, and
applies EA's suppression rules without propagating Steam/Epic/Microsoft suppression.
Account-scoped, protected library caches can survive a temporary service outage.
Library cards and game pages use EA's real portrait covers and landscape artwork.
The game page also shows localized descriptions, developer, publisher, release date,
genres, Windows requirements and up to eight screenshots where EA publishes them.
These public requests carry no account tokens and run separately from entitlement
queries. Metadata failures retain existing artwork and never remove owned games;
titles without artwork keep Crimson's placeholders.

Product metadata is fetched in batches from EA's aggregation service. Screenshots
come from its public Contentful proxy when a game page opens. Only trusted EA image
destinations are accepted, and images use Crimson's shared disk cache. Metadata and
screenshots are stored in the protected catalog, refreshed after 20 minutes, and
retained offline. UI-language changes refresh localized metadata; pre-artwork caches
are upgraded on the next library load. Public cross-store search and separate DLC
management are not implemented yet.

Downloadable Windows DiP offers (EA's current `DownloadInPlace` package type) support:

| Operation | Behavior |
| --- | --- |
| Install | Read the signed CDN ZIP/ZIP64 through bounded HTTP ranges, select a language, validate paths and CRCs, then run the package's EA-signed Touchup installer. A new install requires an empty folder. |
| Update / repair | Verify existing files, replace missing or changed files, remove obsolete recorded files, then rerun setup. File/directory layout changes are supported; conflicts with untracked local files are refused before claiming or deleting those files. This uses the current full archive, not EA's differential patch streams. |
| Verify | Check recorded file sizes and CRCs; mark damaged installations as needing repair. |
| Import | Discover EA uninstall-registry locations or validate a selected folder against the owned content ID. Missing/damaged files are recorded for repair, not silently downloaded. |
| Move | Move to a new folder on the **same drive**, then rerun setup. Overlapping EA installation folders are refused. |
| Uninstall | Remove recorded game files and shortcuts, leaving unrelated files such as local saves alone. |

The shared downloads queue supports progress, transfer graphs, pause, resume and
cancellation. The active operation is restored paused after shutdown; resume
revalidates completed files. Partial individual files restart rather than resuming
mid-file. Cancelling a first install removes the files it wrote; cancelling an update
or repair leaves a recorded, repairable installation.
Touchup finalization is not interrupted after it starts and can request administrator
approval. Desktop and Start menu shortcuts use the normal Crimson launch protocol.
Completed setup is not restored as unfinished work if Crimson closes during
finalization. Interrupted moves resume setup at the recorded destination rather than
trying to move the folder again. Cancelled layout-changing updates remain repairable
and uninstallable; untracked files are preserved.

## Standalone launch

These are deliberately title-specific launch paths, not general EA compatibility:

| Title | Native path | Remaining validation |
| --- | --- | --- |
| Plants vs. Zombies: Battle for Neighborville | EA-issued machine-bound license; signed EA AntiCheat launcher; loopback LSX challenge/session; fresh EA game-auth codes. | The reference POC reached an online public hub. Crimson's port still requires live account/game validation on the target machine. |
| Medal of Honor: Pacific Assault | EA-issued legacy machine-bound license; DiP launcher and its `nolauncher` switch; run-to-play environment. | The reference POC launched the game. Crimson's port still requires live account/game validation on the target machine. |

Other owned titles can be listed and, when their package is supported, installed or
imported, but **Play remains disabled**. Battlelog handoffs, Unravel's diagnostic SDK
license exchange, EA cloud saves, friends, overlay, achievements and broader SDK
facilities are not implemented.

Before launch, close the official EA app/Origin and any previous EA helper/game
session. BFN needs loopback ports **3216 and 3217** available. Crimson does not stop
other applications or disable anti-cheat.

`EADesktop.exe` beside `Crimson.exe` is a second copy of **Crimson's own apphost**, not
the genuine EA client. It enters a headless session-host mode before WinUI startup,
loads the protected account state, obtains a real signed license and supervises the
game. Its process name satisfies BFN's client-discovery requirement. It remains alive
if the main Crimson window exits and finishes when the game exits. Native tokens are
not placed in process arguments.

Only one EA session runs per Windows session at a time. An already-running helper
is detected after Crimson restarts; EA launches and file operations remain blocked
until it finishes, although the game is not reattached to the new window's status
display. Do not replace Crimson's binaries while the independent helper is using them.

## Storage

EA provider data lives in `%LOCALAPPDATA%\Crimson\providers\ea`:

| Location | Contents |
| --- | --- |
| `session.dat` | Current-user-protected OAuth session and account identity; refresh is serialized with the session host. |
| `library\*.dat` | Protected, account-scoped catalog snapshots with localized public metadata and screenshot URLs; hashed filenames. |
| `installed.json` | Install locations, versions, language, CRC/file ownership and repair/setup state. |
| `pending.json` | The active installation operation, without tokens or signed URLs. |
| `license-backups\*.dat` | Protected copies of licenses replaced during launch. |

EA-issued `.dlf` licenses go to
`%PROGRAMDATA%\Electronic Arts\EA Services\License`. Their DSA signatures are verified
before installation; licenses are not fabricated or patched. The account must own the
game and be able to obtain a valid license. File permissions and EA's current services
still apply.

## Build provisioning

The native OAuth client secret and `pc_sign` keys identify the application, not an EA
account. The reference POC caches them in its DPAPI-protected application bootstrap.
Crimson embeds only the production application fields, so end users need neither that
bootstrap nor EA Desktop. Previously created `client.dat` files are no longer read.

On a Windows build machine with access to that bootstrap, run once with PowerShell 7:

```powershell
.\scripts\import-ea-client.ps1 -BootstrapPath '<path to ea_bootstrap.dpapi>'
```

This writes `.local\ea-client.json`, ignored by Git. It does not open the POC's token,
cookie, library or license stores. The bootstrap must be decryptable by the current
Windows account. No Python or EA Desktop executable is needed.

WinUI builds embed that JSON as `Crimson.Ea.ClientCredentials.json` in `Crimson.dll`.
Both the main app and the headless session host read the resource. Portable and MSIX
packages include it automatically; do not ship the loose input file. Builds fail
early if it is missing rather than producing a launcher that asks users for EA Desktop.
Portable Core tests use synthetic application values and need no private build input.

CI and release workflows read the same application-only JSON from the
`EA_CLIENT_CREDENTIALS_JSON` repository secret (see [RELEASING.md](RELEASING.md#ea-application-credentials)).
Other builds can set `-p:EaClientCredentialsPath=<absolute-path>` to an equivalent private input.
The import script maps the POC fields to schema `1`,
`productionPcSignKeys` (base64-encoded 32-byte keys) and `clientSecret`.
Never commit that file or log its contents. Embedded application keys are recoverable
from a distributed binary; they are not a secure place to put account tokens.

## Validation

The portable EA suite uses synthetic OAuth/GraphQL responses, in-memory DiP packages,
real filesystem operations, generated test signatures and ephemeral loopback LSX
listeners. Windows process tests cover the child-only launch environment. Portable
publish and MSIX packaging both include the headless helper.

Live account sign-in and owned title names have been validated with a real account.
The public metadata queries and actual cover/screenshot image responses have also
been exercised without account credentials. Metadata regressions cover projection,
old-cache upgrades, offline persistence, optional failures, URL rejection, locale
changes and account changes while requests are in flight.
Public package metadata was checked for Battlefield V, BFN, MOHPA and Unravel Two;
all currently report `PCWIN`, `DownloadInPlace` and a Windows-style manifest path.
The synthetic installation/import lifecycle uses that same wire format. Installation
regressions also cover file/directory transitions, preservation of untracked files,
cancelled updates, interrupted moves and shutdown during successful setup.

The metadata query shapes were cross-checked against the GPL-3.0
[Maxima GraphQL definitions](https://github.com/ArmchairDevelopers/Maxima/tree/master/maxima-lib/src/core/graphql)
and validated against EA's current public services. EA Desktop is not involved in
metadata retrieval.

```powershell
dotnet test .\Crimson.Core.Tests\Crimson.Core.Tests.csproj -c Release --filter "FullyQualifiedName~Crimson.Core.Tests.Ea"
dotnet test .\Crimson.Tests\Crimson.Tests.csproj -c Debug -p:Platform=x64 --filter "FullyQualifiedName~GameProcessTreeTrackingTests"
```

These checks do not substitute for live downloads, signed Touchup execution,
anti-cheat startup or gameplay validation with an owned game.
