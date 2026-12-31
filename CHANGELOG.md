# Changelog

Release notes are taken from the matching entry here, so every release needs one.

## [Unreleased]

## [1.2.0] - 2026-12-31

- EA support (experimental): connect an EA account to see, install, update and play your EA games, with cloud saves, the EA store and store search. EA Desktop is not required.
- Plants vs. Zombies: Battle for Neighborville, Medal of Honor: Pacific Assault, Battlefield 3 (campaign), Battlefield 4, Battlefield: Bad Company 2, Unravel Two, Need for Speed Payback and Need for Speed Rivals are set up to start from Crimson. Most other EA games can be tried, but are untested and can't sign in online yet.
- Join Battlefield 3 and 4 servers from the Battlelog website while Crimson is running. Battlefield 3 joins often fail because of a problem on EA's servers.
- Install and remove Battlefield 4 expansions under **Properties → DLC**, which now has more room for the list.
- Library cards show install progress and **Play** without hovering, and have a right-click menu and arrow key navigation. Games you own on several stores show which store each card is from.
- Cover art keeps its proportions instead of being stretched.
- Ubisoft games bound to Steam are hidden, and ones not open for download yet show **Coming soon**.
- Ubisoft installs keep trying for about a minute when the connection drops.
- Games no longer stay on **Playing** when they leave another program running.
- Uninstalling no longer fails when another program has the game folder open.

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
