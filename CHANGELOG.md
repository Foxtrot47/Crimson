# Changelog

Release notes are taken from the matching entry here, so every release needs one.

## [Unreleased]

## [1.1.0] - 2026-12-08

Crimson is now a multi-store launcher. Ubisoft Connect joins Epic in one library, search, Downloads queue and Store view, and each store connects independently in **Settings → Accounts**.

- Settings has a Storage page showing cache usage.
- Crimson notifies you when new games are added to your library.
- Library ownership, artwork and public Store details are cached across restarts, so the library appears faster at launch.
- Release builds are trimmed.
- Portable builds update themselves. Crimson checks GitHub for a newer release at startup, at most once a day (switch it off in **Settings → Updates**), downloads it in the background with an in-app notification, and tells you when it is ready. The update installs the next time you restart Crimson, or right away with **Restart to update**. Downloads are checked against the release's published SHA-256 before anything is replaced, and an install that fails restores the previous version. Store and MSIX installs keep updating through Windows.
- Library cards show the cover, title and primary action on hover, so a game can be installed, updated, repaired or started without opening its page.
- With no store connected, the library shows a Sign in card per store. Settings shows each store's logo and signed-in account.
- A saved Ubisoft sign-in shows the cached library at launch, and the library waits for every store before offering to connect one.
- One Import button opens a dialog with a card per store: a connected store imports its installed games, any other offers to sign in. Ubisoft Connect installs are found from either registry view.
- Store sign-in opens a compact dialog headed by the store's logo.
- Cloud saves sync before launch and after exit for games that declare support. When local and cloud copies diverge, choose keep local, keep cloud or skip.
- Play is locked while a game runs unless it allows multiple instances, and the game page shows cloud save progress.
- A game is tracked by its whole process tree, so saves upload when it really exits.
- Content dialogs are sized individually.
- The unused Windows AI/ML runtime is dropped from release assets.
- Ubisoft Connect games install, update, verify, repair, import, move and uninstall from Crimson without Ubisoft Connect, with progress, pause, resume and cancel on the Downloads page.
- Install languages are chosen in the install dialog and changed in the game's properties; only the files they need download.
- Ubisoft games on the R1 and R2 runtimes, such as Watch Dogs 2 and Trackmania, start from Crimson, including EasyAntiCheat titles.
- A Denuvo-protected game activates once: Crimson keeps the token and asks for a new one only when the game rejects it.
- Ubisoft cloud saves, including those made by Ubisoft Connect, sync with a backup before a local save is replaced.
- The Ubisoft library loads in about a second, with names and artwork in the app language.
- Ubisoft registry entries and prerequisites are applied at launch after one administrator prompt per operation, explained first with a 3-second countdown (**Continue** skips it, **Cancel** skips setup). A Ubisoft game does not start until it is approved. Uninstalling the last Ubisoft game removes the setting, unless Ubisoft Connect owns it.
- Ubisoft manifests are checked against their published ID, resumed downloads verify completed files, and the setup helper uses a private pipe and never executes game-supplied programs as administrator.
- Ubisoft games offer Start menu and desktop shortcuts at install, and uninstalling one removes its shortcuts.
- As with Epic, a Ubisoft game does not start while it or one of its add-ons has a running or queued operation. Uninstalling removes nothing without the game's file list, keeps the files of another installation in an overlapping folder, and fails, keeping the game, when a file cannot be deleted.
- A Ubisoft game stays marked running until its saves have uploaded after exit, stays in the sidebar while it runs, and a failure after it started is shown instead of only logged. The Ubisoft library refreshes when it is older than 20 minutes and keeps its games when Ubisoft briefly returns an empty list.
- Session renewals no longer reload the Ubisoft library, and a sign-in Ubisoft refuses signs the account out; a network error does not.
- An Epic install, update or repair interrupted by a crash resumes on the next start, and cancelling an install deletes only files it wrote.
- Game shortcuts open through the `crimson:` protocol instead of pointing at Crimson.exe, so Crimson no longer takes a game's icon in the taskbar and Task Manager. Existing shortcuts are converted on the next start.
- Ubisoft games start without an internet connection, as in Ubisoft Connect's offline mode. A Denuvo game needs one earlier online start.
- Ubisoft sign-in opens Ubisoft's own hosted login page instead of a form built into Crimson, so the same sign-in also leaves the embedded Ubisoft Store signed in.
- Ubisoft Connect's store is browsable from the game page and the shell's Store view.

## [1.0.0] - 2026-10-23

Initial Release
