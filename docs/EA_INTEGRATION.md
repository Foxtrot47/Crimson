# EA app integration

An experimental, native C# provider based on the GPL-3.0 reference
[Foxtrot47/EA-Desktop-RE](https://github.com/Foxtrot47/EA-Desktop-RE), inspected at
`48af44054fcecc4afd1ccccc70beded1c9784041`. EA Desktop is not required, and no EA executable,
account data or game license ships with Crimson.

## Account

**Settings > Accounts > EA app > Connect** opens EA's hosted sign-in page, so EA handles passwords
and MFA. The store browser shares that WebView2 profile but may ask for EA's web sign-in separately.
A temporary refresh failure keeps the session; a rejected refresh token requires reconnecting.

## Library

Owned games come from EA's entitlements and catalog. The library hides, unless installed:

- unlocks, trials, betas and test items, recognised by having no download or no EA store page;
- partner games that EA delivers as a product key (`Unpacked`), such as Rainbow Six Siege;
- games replaced by another owned edition.

Artwork, descriptions and screenshots come from EA's public services without account tokens. They
are cached with the catalog, refreshed after 20 minutes and kept offline.

EA's website has no search. `EaStoreGames` loads its public list (`drop-api.ea.com/game/list`, about
200 games) on the first search, keeps it for six hours and matches titles locally. Entries without a
price are mobile or console games, or no longer sold, and are left out.

## Installation

Windows `DownloadInPlace` offers are supported, with both manifest formats: `DiPManifest` 4.0 and the
older `game` format (2.x and 3.0). Offers whose content ID ends in `_oa` use the full game's package.

| Operation | Behavior |
| --- | --- |
| Install | Reads the CDN ZIP through HTTP ranges, checks paths and CRCs, then runs the package's EA-signed Touchup. The folder takes EA's `installationDirectory` name, because Battle for Neighborville quits when its path contains `™`. |
| Update / repair | Replaces missing or changed files from the full archive, removes obsolete ones and reruns Touchup. Refuses to overwrite untracked files. |
| Import | Finds EA's uninstall entries, or checks a chosen folder against the owned content ID. Damaged files are marked for repair. |
| Move | Same drive only; reruns Touchup. |
| Uninstall | Runs EA's registered `Cleanup.exe`, then removes recorded files that are left. |

- **Permissions:** Touchup leaves `__Installer` writable by administrators only, so uninstalling, or
  changing a file there, asks for approval to reset it. A folder containing a link is refused, because
  the reset would follow it out of the game.
- **Cleanup:** it deletes the whole game folder, so it is skipped when the folder's top level holds
  anything the game did not put there. Its exit code does not report a "No" from the user; Crimson
  checks whether the Windows app entry is gone.
- **Resuming:** finished files are kept, but a partial file restarts. Touchup is never interrupted.

### Add-ons

Only packages that unpack into the game's own folder (catalog directory `\`) install separately. Today
that means Battlefield 4's expansions and operations. Battlefield 3's expansions, and add-ons without a
package, are part of the game's download and are listed as **Included**.

The setup of Final Stand and Night Operations is signed with a certificate Windows does not trust, and
Community Operations' is unsigned. Crimson installs their files without running it. Repairing a game
does not check its add-ons.

## Launch

`EaTitles` lists the games with their own launch settings:

| Title | Differs by | Confirmed in Crimson |
| --- | --- | --- |
| Plants vs. Zombies: Battle for Neighborville | EA AntiCheat launcher | Not yet; the reference project reached an online hub |
| Medal of Honor: Pacific Assault | Legacy machine hash, no SDK session | Not yet; the reference project started it |
| Battlefield 3 | EA Access DRM (`Core\awc.dll`), no SDK session | Campaign to the title screen |
| Battlefield 4 | Legacy machine hash; `BFLauncher.exe` for Battlelog joins | Joined a server from Battlelog |
| Unravel Two | Needs the [license key](#build-provisioning) | Not yet |
| Need for Speed Payback | Legacy machine hash; needs the [license key](#build-provisioning) | Signed in and opened a multiplayer lobby |
| Need for Speed Rivals | Origin Access hash; SDK handshake version 2 | Reached the open world; EA closed its servers |
| Battlefield: Bad Company 2 | No license or SDK session; its package names no launcher | Loaded the first mission |

Without the license key, **Play** stays disabled for Unravel Two and Payback.

### Other titles

Crimson starts the program the package names and picks the machine hash from the version of
`Core\Activation.dll`, or `Core\awc.dll`, as the EA app does:

| Version | Machine hash |
| --- | --- |
| 5.0.0 and later | Current |
| 4.7.6 to 4.11 | Legacy |
| 4.7.0 to 4.7.5 | Not implemented |
| 4.0.0 to 4.6 | Origin Access |
| 3.x | EA Access DRM |

None of these games has been started yet, and their game page says they are untested. **Play** stays
disabled when no supported library is found. Battlefield Hardline is listed in the code only because
its package names Battlelog's launcher.

They can't sign in online. Anything loaded into a game could ask for a code for any OAuth client, so
Crimson only answers for the clients listed in `EaTitle.cs`. Others are logged as
`EA game asked to sign in with the unlisted client …`.

### Session host

`EADesktop.exe` beside `Crimson.exe` is a second apphost for Crimson, not EA's client; games look for
that process name. It gets the license, serves the SDK on loopback ports **3216 and 3217** and
supervises the game, even after Crimson's window closes. Close the EA app or Origin before playing.
Only one EA session runs at a time, and EA file operations wait for it. Friends, the overlay and
achievements are not implemented.

### Battlelog

Battlefield 3 and 4 servers are joined from [Battlelog](https://battlelog.battlefield.com), which hands
the join to `127.0.0.1:3215`. Crimson listens there only while an EA account is connected and one of
these games is installed, and answers only Battlelog's own pages. The browser may ask once for
permission to reach apps on the device. Join parameters carry credentials: they go to the session host
over standard input and are never logged.

EA's servers sometimes leave the host account out of a Battlefield 3 join, which crashes the game
(`0xc0000005` in `bf3.exe`). It happens with EA's own app too. Crimson can only report it.

## Cloud saves

Cloud saves cover playable games with `saveFileCriteria` in their catalog entry; criteria with unknown
syntax turn them off for that game. They sync before launch and after exit. EA treats all saves of a
game as one state, so a sync goes one way for every file, and Crimson asks when both sides changed.
Downloads are checked first, and the latest five backups of replaced saves are kept. If every local
save is gone, nothing is uploaded. If Crimson is closed while the game runs, the upload waits for the
next session.

## Storage

Provider data lives in `%LOCALAPPDATA%\Crimson\providers\ea`. The session, catalog and license backups
are protected for the current Windows user.

| Location | Contents |
| --- | --- |
| `session.dat` | OAuth session and account identity |
| `library\*.dat` | Catalog per account |
| `installed.json`, `pending.json` | Installed games and the unfinished operation |
| `license-backups\*.dat` | Licenses replaced during launch |
| `cloudsaves\`, `savegames-backup\` | Last synced cloud state and replaced saves |

EA's signed `.dlf` licenses go to `%PROGRAMDATA%\Electronic Arts\EA Services\License` after their
signature is verified.

## Build provisioning

WinUI builds embed EA's application credentials, which identify the app and not an account, from the
Git-ignored `.local\ea-client.json`. Never commit or log that file. Create it once with PowerShell 7,
from a reference-project bootstrap that the current Windows account can decrypt:

```powershell
.\scripts\import-ea-client.ps1 -BootstrapPath '<path to ea_bootstrap.dpapi>'
```

Add `-EaDesktopPath '<path to EADesktop.exe>'` to include the license key that Unravel Two and Need for
Speed Payback need. Only build 13.809.0.6322 is accepted.

Use `-p:EaClientCredentialsPath=<absolute path>` for a file elsewhere. Without access to the
credentials, build with the tests' synthetic values; everything except EA sign-in works:

```powershell
dotnet build Crimson.WinUI/Crimson.WinUI.csproj -c Debug -r win-x64 -p:Platform=x64 -p:EaClientCredentialsPath=..\Crimson.Tests\Ea\SyntheticClient.json
```

CI and releases use a secret instead; see [RELEASING.md](RELEASING.md#ea-application-credentials).

## Tests

```powershell
dotnet test .\Crimson.Core.Tests\Crimson.Core.Tests.csproj -c Release --filter "FullyQualifiedName~Crimson.Core.Tests.Ea"
```

They use synthetic accounts and packages, and need no credentials or installed games. They do not
replace trying downloads, Touchup, cloud saves and launches with an owned game.
