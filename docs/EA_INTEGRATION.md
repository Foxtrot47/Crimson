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
applies EA's suppression rules without propagating Steam/Epic/Microsoft suppression. A game that
another owned edition replaces stays listed while it is installed.
Account-scoped, protected library caches can survive a temporary service outage.
EA also lists in-game unlocks, trials, betas and internal test items as full games. The library hides
those without a download or an EA store page, unless they are installed. The same goes for partner games
such as Rainbow Six Siege, which EA delivers as a product key and a browser download (`Unpacked`).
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
are upgraded on the next library load.

Store search covers the games EA's website sells in the user's region. The site has no search
API or search page, so `EaStoreGames` loads its public list (`drop-api.ea.com/game/list`, about 200
games) on the first search, keeps it in memory for six hours and matches titles locally. Entries
without a price are left out: those are mobile and console games, and games EA no longer sells. The
first search takes a few seconds; results from other stores are shown meanwhile.

Downloadable Windows DiP offers (EA's current `DownloadInPlace` package type) support the
operations below. Both manifest formats are read: `DiPManifest` 4.0, and the `game` format
(versions 2.x and 3.0) that Battlefield 3, Bad Company 2 and Need for Speed Rivals still
ship. Trial and EA Play offers, whose content ID ends in `_oa`, use the full game's package.

| Operation | Behavior |
| --- | --- |
| Install | Read the signed CDN ZIP/ZIP64 through bounded HTTP ranges, select a language, validate paths and CRCs, then run the package's EA-signed Touchup installer. A new install requires an empty folder, named as EA's catalog names it (`installationDirectory`) rather than after the title: Battle for Neighborville quits at startup when its path contains `™`. |
| Update / repair | Verify existing files, replace missing or changed files, remove obsolete recorded files, then rerun setup. File/directory layout changes are supported; conflicts with untracked local files are refused before claiming or deleting those files. This uses the current full archive, not EA's differential patch streams. |
| Verify | Check recorded file sizes and CRCs; mark damaged installations as needing repair. |
| Import | Discover EA uninstall-registry locations or validate a selected folder against the owned content ID. Missing/damaged files are recorded for repair, not silently downloaded. The language is the one whose files are in the folder. |
| Move | Move to a new folder on the **same drive**, again under EA's folder name, then rerun setup. Overlapping EA installation folders are refused. |
| Uninstall | Run EA's own registered cleanup, then remove any recorded files and shortcuts that are left. |

### Add-ons

Owned add-ons with a package of their own are offered in the install dialog and in the game's
**Properties → DLC**, like Epic's. EA links an add-on to its game through the shared master title.
Only packages that unpack into the game's own folder qualify (catalog directory `\`), which today
means Battlefield 4's five expansions and three free operations. Battlefield 3's expansions name a
subfolder and are not offered: the game's own package already has their maps. Add-ons without a package,
such as Battlefield 1's expansions, are part of the game's download too and unlock through the account.
**Properties → DLC** lists both kinds as **Included**, ticked and locked.

An add-on needs its game installed and set up, and records its own files under that game. Files an
imported game already has are verified instead of downloaded. Its signed setup (`pdlcinstall`) registers
an uninstaller (`uninstall_pdlc`), which Crimson runs with administrator approval when the add-on is removed.
EA signed the setup of Final Stand and Night Operations with a certificate Windows does not trust, and
Community Operations' has no signature. Crimson never runs those; the files are installed without the registration.
Uninstalling a game removes its add-ons, and moving it takes them along. Repairing a game does not check them.

Downloads use up to 16 parallel range requests, like the other stores. Each connection takes
the next 1 MiB block as soon as it finishes one; up to 64 MiB wait in memory while the files
are unpacked in package order. Blocks already in flight still arrive after a pause.
Asking EA for the package is retried five times over about a minute when EA cannot be reached
(`ConnectionRetry`, shared by all stores). So is each block of a download, and loading the library
when none is saved yet.
Sign-in, license and game-code requests are never repeated.

The shared downloads queue supports progress, transfer graphs, pause, resume and
cancellation. The active operation is restored paused after shutdown; resume
revalidates completed files. Partial individual files restart rather than resuming
mid-file. Cancelling a first install removes the files it wrote; cancelling an update
or repair leaves a recorded, repairable installation.
Touchup finalization is not interrupted after it starts and can request administrator
approval. It also installs the extra components an older package offers, such as Battlefield 3's
PunkBuster service, which its online servers require. Exit codes 3010 and 1641 (restart needed) count as success; the code is logged.
Touchup also leaves the game's `__Installer` folder writable by administrators only. Uninstall, and a repair
or update that has to change a file there, first asks for administrator approval to restore that folder's
inherited permissions. Declining it leaves those files, and on uninstall the whole game, untouched. A folder
that contains a link is refused, because the permission reset would follow it out of the game.
Uninstall first runs the signed `Cleanup.exe` that touchup registered under `Common Files\EAInstaller`, with administrator
approval. It removes the Windows app entry, firewall rules and newer games' anti-cheat registration, deletes the
whole game folder, and asks in its own dialogs before uninstalling and, for some games, before deleting saved games. Answering No
to the uninstall leaves the game untouched; since the exit code does not report that, Crimson checks whether the app entry is gone.
Cleanup is skipped, and only recorded files are removed, when no matching entry exists or when the top level of the folder holds
anything the game did not put there. PunkBuster is shared between games and stays installed.
Desktop and Start menu shortcuts use the normal Crimson launch protocol.
Completed setup is not restored as unfinished work if Crimson closes during
finalization. Interrupted moves resume setup at the recorded destination rather than
trying to move the folder again. Cancelled layout-changing updates remain repairable
and uninstallable; untracked files are preserved.

## Standalone launch

These titles have their own launch settings. Every other installed game is
[worked out from its files](#other-titles):

| Title | Native path | Remaining validation |
| --- | --- | --- |
| Plants vs. Zombies: Battle for Neighborville | EA-issued machine-bound license; signed EA AntiCheat launcher; loopback LSX challenge/session; fresh EA game-auth codes. | The reference POC reached an online public hub. Crimson's port still requires live account/game validation on the target machine. |
| Medal of Honor: Pacific Assault | EA-issued legacy machine-bound license; DiP launcher and its `nolauncher` switch; run-to-play environment. | The reference POC launched the game. Crimson's port still requires live account/game validation on the target machine. |
| Battlefield 3 | EA-issued license for EA Access DRM (`Core\awc.dll`), which has its own machine hash and stores the signature as Base64; `bf3.exe -webMode SPOFFLINE` for the campaign or `BF3WebHelper.exe` for a Battlelog launch. | Crimson started the campaign to the title screen on a real account. Battlelog joins still require live validation. |
| Battlefield 4 | EA-issued legacy machine-bound license; `bf4.exe` for the game's own menu or `BFLauncher.exe` for a Battlelog join; loopback SDK session. | The reference POC played from the native menu. Crimson joined a server from Battlelog on a real account. |
| Unravel Two | EA-issued machine-bound license; the game trades an SDK ticket for a second license. Needs the optional [license key](#build-provisioning) in the build. | Crimson's port still requires live account/game validation on the target machine. |
| Need for Speed Payback | EA-issued legacy machine-bound license; `NeedForSpeedPayback.exe` directly; the game trades an SDK ticket for a second license, as Unravel Two does, and needs the same [license key](#build-provisioning). Its online sign-in asks for codes for two OAuth clients. | Crimson started the game on a real account, signed in and opened a multiplayer lobby. Races still require live validation. |
| Need for Speed Rivals | EA-issued license bound to Battlefield 3's machine hash fields, in the later license file format; `NFS14.exe` directly; loopback SDK session with handshake version 2, which keeps the challenge key. EA closed its online services in October 2025. | Crimson started the game on a real account and reached the open world. |
| Battlefield: Bad Company 2 | No license or SDK session: the game predates EA's activation library. Its package names no launcher, so Crimson starts `BFBC2Game.exe`. | Crimson started the game and its campaign loaded the first mission. Online play is untested. |

Without the license key, **Play** stays disabled for Unravel Two and Need for Speed Payback.
Friends, overlay, achievements and broader SDK facilities are not implemented;
Crimson leaves those SDK requests unanswered.

### Other titles

Crimson starts the program named by the installed package and picks the machine hash from the
version of the game's `Core\Activation.dll`, or `Core\awc.dll`, using the EA app's own table:

| Version | Machine hash |
| --- | --- |
| 5.0.0 and later | Current |
| 4.7.6 to 4.11 | Legacy |
| 4.7.0 to 4.7.5 | Not implemented |
| 4.0.0 to 4.6 | Origin Access |
| 3.x | EA Access DRM |

These games get an SDK session and, when the build has the license key, the SDK license exchange.
Their game page says that Crimson hasn't been tested with them. **Play** stays disabled when the
library is missing or its version isn't covered. Battlefield Hardline is listed in the code only
because its package names Battlelog's launcher instead of the game; it is untested too.

The table gives the right hash for all seven licensed titles above. For the other owned games it was only
checked against the files in their packages; none of them has been started. Need for Speed Heat is
the least certain: EA licenses `195133_oa` to an EA Play account, while the game looks for `195133`.

An unlisted game can't sign in online. It names the OAuth client it wants a code for, and anything
loaded into the game could name any client, so Crimson only hands out codes for the clients listed in
`EaTitle.cs`. A refused name is logged as `EA game asked to sign in with the unlisted client …`.

Before launch, close the official EA app/Origin and any previous EA helper/game
session. Every title except Pacific Assault, Battlefield 3 and Bad Company 2 needs loopback ports
**3216 and 3217** available. Crimson does not stop other applications or disable anti-cheat.

`EADesktop.exe` beside `Crimson.exe` is a second **apphost for Crimson itself**, not
the genuine EA client. Its file description, which Task Manager shows, is
**Crimson EA Launch Helper**. It enters a headless session-host mode before WinUI startup,
loads the protected account state, obtains a real signed license and supervises the
game. Its process name satisfies BFN's client-discovery requirement. It remains alive
if the main Crimson window exits and finishes when the game exits. Native tokens are
not placed in process arguments.

Only one EA session runs per Windows session at a time. An already-running helper
is detected after Crimson restarts; EA launches and file operations remain blocked
until it finishes, although the game is not reattached to the new window's status
display. A blocked file operation says so, and an interrupted one is still restored, paused.
Crimson does not install its own update while the helper is using its files; do not replace them by hand either.

### Battlelog

Battlefield 3 and 4 servers are joined from [Battlelog](https://battlelog.battlefield.com),
which hands the join to a launcher on `127.0.0.1:3215`. Crimson listens there only while
it is running, an EA account is connected and one of these games is installed. Requests are
answered only when they come from Battlelog's own pages. They can query or start those games
and ping up to 20 public game server addresses at a time. If another EA client holds the port,
Crimson logs a warning and tries again when the library changes.

No browser plugin is needed. The browser may ask once whether Battlelog can reach apps on this
device; joins need that permission. After the launch, the game's own web helper reports its
progress to the page on port 4219. Battlefield 3's helper also starts the game, and Crimson
closes it when the game ends. Battlefield 3 1.6.0.1 includes the maps of every expansion, and
Crimson reports those to Battlelog as installed, along with the add-ons installed for Battlefield 4.

EA's servers sometimes leave the server's host account out of a Battlefield 3 join. The game then
crashes while connecting (`0xc0000005` in `bf3.exe`), and Battlelog shows no reason. It happens with
EA's own app too, and Crimson cannot prevent it. The game page warns about it, and when the game
crashes this way within two minutes of a Battlelog launch, Crimson says that the server did not respond.

Join parameters carry sign-in credentials. They reach the session host over standard input
and are never logged. Battlelog is told that a launch worked only after Battlefield 4 has
connected to Crimson's SDK server, or Battlefield 3, which has no SDK connection, is running.

## Cloud saves

Cloud saves apply to playable games whose catalog entry contains `saveFileCriteria`. The
rules are matched the way the EA app matches them; criteria with unknown syntax turn cloud
saves off for that game rather than risk syncing the wrong files.

| When | Behavior |
| --- | --- |
| Before launch | Downloads the cloud state if only the cloud changed. If both sides changed, Crimson asks which to keep. |
| After exit | Uploads the local state if it changed. The game stays marked as running until the upload ends. If every local save is gone, nothing is synced; the cloud copy is restored before the next launch. |

EA treats all saves of a game as one state, so a sync goes one way for all files. Downloads
are checked against the size and MD5 in EA's manifest before any local file changes, and a
cloud name outside the game's save rules stops the sync. Replaced or removed files are
backed up first; the latest five backups per account and game are kept. A failed sync never
blocks playing and is retried at the next launch or exit.

The upload runs in the main app. If Crimson is closed while the game runs, those saves are
uploaded after the next session instead.

## Storage

EA provider data lives in `%LOCALAPPDATA%\Crimson\providers\ea`:

| Location | Contents |
| --- | --- |
| `session.dat` | Current-user-protected OAuth session and account identity; refresh is serialized with the session host. |
| `library\*.dat` | Protected, account-scoped catalog snapshots with localized public metadata and screenshot URLs; hashed filenames. |
| `installed.json` | Install locations, versions, language, CRC/file ownership and repair/setup state. |
| `pending.json` | The active installation operation, without tokens or signed URLs. |
| `license-backups\*.dat` | Protected copies of licenses replaced during launch. |
| `cloudsaves\<account>\<game>.json` | The cloud state this computer last matched; hashed names. |
| `savegames-backup\<account>\<game>\<timestamp>\` | Local saves replaced or removed by a cloud download. |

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

Unravel Two and Need for Speed Payback also need the key that reads the game token in EA's signed licenses. Add
`-EaDesktopPath '<path to EADesktop.exe>'` to read it from build 13.809.0.6322; other builds
are refused. Without it everything else works and those two games cannot be played.

WinUI builds embed that JSON as `Crimson.Ea.ClientCredentials.json` in `Crimson.dll`.
Both the main app and the headless session host read the resource. Portable and MSIX
packages include it automatically; do not ship the loose input file. Builds fail
early if it is missing rather than producing a launcher that asks users for EA Desktop.
Portable Core tests use synthetic application values and need no private build input.

Contributors without the bootstrap can build with the tests' synthetic values. Everything works
except EA sign-in, which EA rejects:

```powershell
dotnet build Crimson.WinUI/Crimson.WinUI.csproj -c Debug -r win-x64 -p:Platform=x64 -p:EaClientCredentialsPath=..\Crimson.Tests\Ea\SyntheticClient.json
```

CI and release workflows read the same application-only JSON from the
`EA_CLIENT_CREDENTIALS_JSON` repository secret (see [RELEASING.md](RELEASING.md#ea-application-credentials)).
Other builds can set `-p:EaClientCredentialsPath=<absolute-path>` to an equivalent private input.
The import script maps the POC fields to schema `1`,
`productionPcSignKeys` (base64-encoded 32-byte keys), `clientSecret` and the optional
`licenseKey` (base64-encoded, 16 bytes).
Never commit that file or log its contents. Embedded application keys are recoverable
from a distributed binary; they are not a secure place to put account tokens.

## Validation

The portable EA suite uses synthetic OAuth/GraphQL responses, in-memory DiP packages,
real filesystem operations, generated test signatures and ephemeral loopback LSX
listeners. Cloud saves run against an in-memory lock service and object store, and the
Battlelog bridge over real loopback HTTP. Windows process tests cover the child-only launch
environment. Portable publish and MSIX packaging both include the headless helper.

Live account sign-in and owned title names have been validated with a real account.
The public metadata queries and actual cover/screenshot image responses have also
been exercised without account credentials. Metadata regressions cover projection,
old-cache upgrades, offline persistence, optional failures, URL rejection, locale
changes and account changes while requests are in flight.
The packages of all 27 installable offers on a real account were opened from EA's CDN with
the production code: manifest, language selection, file paths and the signature of the setup
program. One, a replaced Battlefield 2042 pre-order, is refused by EA and reported as no
longer offered for download. Medal of Honor: Pacific Assault was then installed, verified,
damaged, repaired and uninstalled in full, without running its setup program.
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

These checks do not substitute for live downloads, signed Touchup execution, cloud save
syncs with a real account, anti-cheat startup or gameplay validation with an owned game.
