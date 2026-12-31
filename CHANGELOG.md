# Changelog

Release notes are taken from the matching entry here, so every release needs one.

## [Unreleased]

- Connect an EA account on EA's own sign-in page; EA Desktop is not required. Owned base games join the combined library with EA's covers, descriptions and screenshots.
- EA's in-game unlocks, trials, betas and internal test items stay out of the library. So do copies Crimson can't install: EA games delivered as a product key and Ubisoft games bound to Steam.
- Ubisoft games that aren't open for download yet show **Coming soon** instead of an install button that fails.
- Install, update, verify, repair, import, move and uninstall downloadable EA games, with parallel downloads, language selection, pause, resume and cancel.
- Plants vs. Zombies: Battle for Neighborville, Medal of Honor: Pacific Assault, Battlefield 3 (campaign), Battlefield 4, Battlefield: Bad Company 2, Unravel Two, Need for Speed Payback and Need for Speed Rivals start from Crimson. Most other EA games can be played too, but they are untested: their game page says so, and they can't sign in online yet.
- Join Battlefield 3 and 4 servers from the Battlelog website while Crimson is running. Installing Battlefield 3 also installs PunkBuster, which its servers require. EA's Battlefield 3 servers often fail joins; its game page warns about this, and Crimson tells you when it happens.
- Install and remove owned Battlefield 4 expansions and operations, when installing the game or later under **Properties → DLC**.
- Owned EA DLC that is part of the game's own download, such as the Battlefield 1 and Battlefield 3 expansions, is listed there as **Included**.
- The **DLC** tab uses the dialog's full height, keeps **Apply** in view and asks about removals in a small popup.
- EA cloud saves sync before launch and after exit, with a backup before any local save is replaced and a prompt when both sides changed.
- The embedded EA store opens alongside the Epic and Ubisoft stores, and the search box finds the games EA sells in your region.
- Ubisoft installs no longer fail at once when the connection to Ubisoft drops as they start. Like Epic and EA installs, they keep trying for about a minute.
- A game no longer stays on **Playing** after you quit when it leaves another program running, such as Logitech's wheel software. The button also stays locked from the click until the game is up, instead of briefly offering **Play** again.
- Uninstalling no longer fails when another program still has the emptied game folder open.
- Cover art keeps its proportions instead of being stretched. Portrait covers fill the card; square and wide ones sit on a blurred background.
- Library cards show install progress, and the Play button on installed games, without hovering. Games you own on several stores show which store each card is from, and games without cover art show their title. Right-click a game, or use the **⋯** button on an installed one, for **Play**, **Browse files**, **Create desktop shortcut**, **Properties** and **Uninstall**. Move between cards with the arrow keys.

## [1.1.1] - 2026-12-23

- Ubisoft sign-in is Crimson's own email, password and authenticator form again, because signing in through Ubisoft's web page stopped working. The embedded Ubisoft Store no longer opens signed in; sign in on the store page itself.
- After signing in to a store, the sign-in dialog stays open until that store's library has loaded, so games no longer appear afterwards.
- Security: updated the bundled .NET runtime to 10.0.16 and Microsoft's libraries to 11.0.1, fixing high-severity denial-of-service vulnerabilities (CVE-2026-128145, CVE-2026-136570).

## [1.1.0] - 2026-12-08

Crimson is now a multi-store launcher. Ubisoft Connect joins Epic in one library, search, Downloads queue and Store view. Connect each store in **Settings → Accounts**.

### Ubisoft Connect

- Install, update, verify, repair, import, move and uninstall games without Ubisoft Connect, with pause, resume and cancel.
- Choose install languages up front; only the files they need download.
- R1 and R2 games such as Watch Dogs 2 and Trackmania start from Crimson, including EasyAntiCheat and Denuvo titles, and offline after one online start.
- Cloud saves sync with a backup before any local save is replaced.
- Sign-in uses Ubisoft's own login page, and the embedded Ubisoft Store opens signed in.
- Registry entries and prerequisites are applied after one explained administrator prompt.

### Updates

- Portable builds update themselves from **Settings → Version & updates**: a daily check, a background download with notifications, and an install on the next restart or with **Restart to update**.
- Downloads are verified against the published SHA-256, and a failed install restores the previous version. Store and MSIX installs keep updating through Windows.

### Library

- Library cards show the primary action on hover, so you can install, update, repair or play without opening the game.
- One Import dialog with a card per store; stores you have not connected offer sign-in.
- Cloud saves sync before launch and after exit, with a conflict dialog.
- The library and artwork load from cache at launch, and Crimson notifies you of new games.
- Settings has a Storage page showing cache usage.
- Game shortcuts open through `crimson:` links, so Crimson no longer takes a game's taskbar icon.
- An Epic install interrupted by a crash resumes on the next start.
- Release builds are trimmed and no longer ship the unused Windows AI runtime.

## [1.0.0] - 2026-10-23

Initial Release
