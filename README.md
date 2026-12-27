# Tetz's Mod Manager

A mod manager for Railroader 0.6 on Windows. It installs mods into the game's home folder, keeps Preferences.json in
step, checks Nexus Mods for updates, handles Nexus "Mod Manager Download" links, and keeps a copy of every installed
archive.

It's a personal tool shared as is: it works for my game, it may not cover yours. Back up your Mods folder and
Preferences.json before trying it.

## Requirements

- Windows 10/11 and the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0).
- For Nexus downloads: your personal Nexus Mods API key, saved in a text file (nexusmods.com > Site preferences > API
  keys). **Update** needs a Premium account; free accounts with a key can still use the "Mod Manager Download" button on
  a mod's page. Update checks work without a key; then **Update** opens the file's Nexus page, and you drop the
  downloaded file on the window.
- For 7z and rar archives: [7-Zip](https://www.7-zip.org/) in `C:\Program Files\7-Zip`.

## Install

Unzip the release anywhere and run `TetzModManager.exe`. Open **Settings...** to choose the archive folder and the API
key file, and to make Nexus links open here ("Handle Nexus links here"; links for other games are passed on to the
handler that was there before, and "Give Nexus links back" restores it).

## What it does

- **The list comes from the mods themselves.** Each folder in `Mods` is read from its `Info.json` (identifier, name,
  version, author, dependencies). A mod is known by its identifier, never by its folder name or the name of the archive
  it came in, so the same mod under two names is one mod.
- **The game's home folder** is found the way the game finds it: Steam's `-homedir` launch option when set, else
  `Documents\Railroader`. A folder set in Settings overrides it.
- **Packages.** The list shows packages: what one archive (or unzipped folder) installed. One archive can hold several
  mods, at any depth (the game reads only Mods' top folders, so each becomes its own folder there). The details pane
  lists each mod, with its own enable box.
  - **Shared mods**: some authors bundle a library with each of their packs. Such a mod belongs to every package
    carrying it; installing a pack never puts an older copy over a newer one; uninstalling a pack keeps it while another
    installed package carries it.
  - A new archive updates the installed package with the same **core** (the mods no other mod in the archive requires),
    so bundled parts don't merge two packs, and packages from different Nexus pages never match.
  - **Add-ons**: an archive without an `Info.json` whose top folder is an installed mod's folder (extra files for
    another mod) puts its files into that folder. They are put back whenever that mod is reinstalled or updated, and
    removed with the add-on.
  - **Install as separate mods...** installs an archive that is only a bundle of unrelated mods (a test pack) as one
    package per mod.
- **Installs** from an archive (zip; 7z/rar through 7-Zip), an unzipped folder (both can be dropped on the window), or a
  Nexus link:
  - an installed mod is replaced in its own folder; a new one gets the archive's folder name;
  - a mod with the same version but newer files (test builds often keep their version) counts as an update;
  - each replaced folder is kept for **Roll back** (one earlier version per mod);
  - when a new file no longer carries some of the mods of the package it updates or replaces (a pack merged into one
    mod, a car dropped from a pack), it lists them and asks: uninstall them, keep them as a package of their own, or
    cancel. A Nexus file the update check offered for a package replaces that package even when its mods look
    different;
  - an archive or folder with only some of a package's mods (a per-pack zip made from a multi-pack download) updates
    them inside that package: it keeps its other mods and its archive, and the zip is filed beside it;
  - Preferences.json gets the new version, or a new enabled entry (none for a mod that loads because another requires
    it: see below). Everything else in the file is written back as it
    was; the last 20 versions of the file are kept in `%APPDATA%\TetzModManager\preferences-backups`;
  - an install, roll back or uninstall that fails part-way (a file in use, a full disk) is undone: every mod, kept copy
    and setting is put back as it was, and the log says so;
  - nothing is changed while Railroader runs; it asks first for an older version, a blocked folder or an add-on.
- **Archive**: each package's archive is copied to the archive folder (a folder install is zipped); the package's
  previous archive is deleted, so there is one per package.
- **Uninstall** removes a package's mods and their Preferences.json entries. Its archive stays in the archive folder
  (install it from there to get it back), so no rollback copy is kept; a test build, or a package installed before the
  archive folder existed (no archive), keeps one.
- **Check for updates** matches each package to its Nexus file and finds that file's newest version. Legacy (2025.1) files
  are never offered: uploaded before 2026.1, or named or numbered "Legacy" or "2025.1". A hidden page offers nothing. It needs no API
  key. **Update** downloads and installs it (with a key; without one it opens the Nexus page). The check also runs by
  itself when the manager opens (if the last one is more than an hour old) and every 6 hours while it's open
  (Settings); nothing installs until you press Update or Update all.
- **Manager updates**: on opening (at most every 6 hours) and with Check for updates, the manager looks for a newer
  release of itself on GitHub and offers it with its notes: Yes downloads it, closes the manager and starts the new
  version; No skips that version.
- **Local edits** (optional, Settings): a folder of your own edits to other authors' mods, one folder per mod named
  like its folder in Mods. Those mods get a note, the update check names them, and updating one asks first, since the
  update replaces the edited files: if the author's update fixes what your edit was for, the edit can go.
- **Import from Vortex** groups the installed mods into packages from Vortex's Railroader downloads and links them to
  Nexus (Vortex names downloads `<name> <mod id> <version> <timestamp> <id>.zip`); it can copy those downloads into the
  archive. Before leaving Vortex, note that removing a game from Vortex deletes every file it deployed: copy the
  deployed mods out first.
- **Right-click menus**: on a package, Update, Enable/Disable (several packages at once), Open folder, Show archive
  in Explorer, Nexus page, Link to Nexus, Copy name/identifiers, Roll back and Uninstall; on a mod in the details
  pane, Enable/Disable, Open folder and Copy identifier.
- **Windows remember** their size and position (and the main window its splitters) between runs.
- **Why a mod isn't enabled**: the Notes column says why the game won't load a mod, by the game's own rules (0.6.3):
  disabled; no entry in Preferences.json, and which mods that require it aren't loaded; a required mod missing, too old
  or unable to load itself; an incompatible mod enabled; another game version needed; DLL mods switched off; another copy
  of it used; a Unity Mod Manager mod. Enabling a mod without an entry adds one. The On box's tooltip says the same.
- **Required mods**: a mod that another loaded mod requires loads by itself, and the game takes its entry out of
  Preferences.json. Such a mod's On box is locked and names the mods that require it. When you disable or uninstall the
  last of them, the manager gives it an entry so it stays enabled (and says so in the log), unless it's a library that
  came in a package whose other mods require it.
- **Notes** also flag the same mod in two folders, a Preferences.json version differing from the folder's, a game-version
  pin, and a package member missing from Mods.

## Command line (0.4.0)

`tmm.exe`, in the same folder, does the window's jobs from a terminal or a script. `<mod>` is an identifier, a package
or folder name, or any part of one that fits only one package.

| Command | |
|---|---|
| `tmm status` | home folder, whether the game runs, counts, updates, test builds, version mismatches |
| `tmm list [text]` | installed packages; `--updates`, `--notes`, `--off`, `--test` |
| `tmm info <mod>` | one package in full |
| `tmm check` | ask Nexus for updates |
| `tmm install <archive, folder or nxm link>...` | `--test`, `--separate`, `--leftovers keep` or `remove`, `--dry-run` |
| `tmm update <mod>...` or `--all` | download and install updates (needs the API key and Premium); `--dry-run` |
| `tmm rollback <mod>` | put back the copy from before the last install |
| `tmm enable <mod>...`, `tmm disable <mod>...` | a package, or one mod of it by its identifier |
| `tmm uninstall <mod>` | lists what goes; `--yes` does it |
| `tmm sync` | give Preferences.json the installed versions (the game stops at startup when they differ) |

- **It never answers a question for you.** Where the window would ask (an older version, your own local edit, add-on
  files, mods the new file no longer carries), it prints the question, leaves that one alone and ends with exit code 3.
  `--yes` or `--leftovers` answers it.
- **Test builds**: `install --test` puts a build of your own in and keeps Preferences.json in step, but doesn't archive
  it. However many you install, `rollback` returns to the release you had before the first, still linked to its Nexus
  file (0.4.1), so update checks know it again.
- **Exit codes**: 0 done, 1 failed, 2 wrong command or mod, 3 needs an answer, 4 Railroader is running, 5 another job is
  changing mods. `--json` (status, list, info, check) prints JSON. `--wait <seconds>` sets how long to wait for another job.
- The window can stay open: the two take turns, and the window reads the list again when the command line changed
  something. What the command line does is in the same `log.txt`, marked `[tmm]`.

Its own files: `%APPDATA%\TetzModManager` (settings, package list, Preferences.json backups, window places) and
`%LOCALAPPDATA%\TetzModManager` (rollback copies, work folder).

## Build

```bash
dotnet build TetzModManager.sln
dotnet publish src/App/App.csproj -c Release -o <folder>   # the folder name must not contain an apostrophe
dotnet publish src/Cli/Cli.csproj -c Release -o <folder>   # the command line tool, into the same folder
# release build: no debug files or local paths in the DLLs
dotnet publish src/App/App.csproj -c Release -o <folder> -p:DebugType=none -p:DebugSymbols=false "-p:PathMap=<repo folder>=."   # and Cli.csproj
# smoke test: reads a real home folder, installs into a throwaway one
TETZMM_DATA=<scratch> dotnet run --project tools/SmokeTest -- "<home>" "<folder of mod zips: Vortex downloads or the archive>" "<mod zip>" "<older zip of that mod>" [online]
# the command line tool's tests (nothing real is read)
TETZMM_DATA=<scratch> dotnet run --project tools/SmokeTest -- cli
# the manager's own update, into a folder with accents in its name
TETZMM_DATA=<scratch> dotnet run --project tools/SmokeTest -- selfupdate
```

`TETZMM_DATA` moves all of the tool's own files (settings, state, rollback copies, work folder) for tests;
`TETZMM_SNAPSHOT=<png>` (with `TETZMM_SELECT=<name>`, `TETZMM_VIEW=<view number>`) renders the window to a file and closes it.

## Licence

MIT, see [LICENSE](LICENSE).
