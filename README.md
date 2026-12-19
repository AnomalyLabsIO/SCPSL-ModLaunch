# SCPSL-ModLaunch

A Windows launcher that installs mods for **SCP: Secret Laboratory** using SCPSL-ModPatch, the [MelonLoader fork](https://github.com/AnomalyLabsIO/MelonLoader) and the player and FastResources tool from [SCPSL.Modding](https://github.com/AnomalyLabsIO/SCPSL.Modding).

Modded clients disable central authentication and the external anti-cheat. Patched clients can use the `host` command or connect to servers with `online_mode` disabled.

## Install and use

1. Install the Windows x64 .NET 6 Desktop Runtime, version 6.0.36 or later in the 6.0 series.
2. From [Releases](https://github.com/AnomalyLabsIO/SCPSL-ModLaunch/releases), save `SCPSL-ModLaunch.exe` in an empty folder outside Steam for online setup, or extract the entire `SCPSL-ModLaunch-win-x64.zip` there for offline setup. Keep the `.modlaunch` folder beside the EXE.
3. Run the launcher and choose your game's `SCPSL.exe`. ModLaunch checks the available space, copies the game into that folder and opens the launcher. If you already have a separate copy, put the launcher beside its `SCPSL.exe` and run it there.
4. Click **Launch** to get started. For offline setup, turn off **Check for updates** first.

If you start ModLaunch in the live Steam game folder or a subfolder, choose **No** at the warning to exit without making changes. **Yes** continues in that location.

> You can add SCPSL-ModLaunch.exe to your Steam library as a non-Steam game to start the game with mods from Steam.

**Launch** keeps verified originals under `.modlaunch`, patches the game and installs the matching loader. The player loads `MelonLoader/net6/MelonLoader.Bootstrap.dll` directly. ModLaunch automatically moves the old `Plugins/SCPSL.ML.Bootstrap.dll` to `.modlaunch/runtime-history` and any game-root `winhttp.dll` to `.modlaunch/proxy-history`.

**Copy game files...** updates or repairs an existing copy directly from a clean install, even if Launch or Unpatch fails. The picker starts in the last folder you copied from, or in the Steam installation if ModLaunch can find it. ModLaunch copies only new or changed files, keeps your local player and mods in place, and archives the old FastResources receipt after replacing the audio assets. Click **Launch** to play with mods again.

**Unpatch** restores the retained game files and undoes FastResources changes. It is available when ModLaunch detects a patched game. For an older standalone patch, Launch and Unpatch can recover `GameAssembly.dll` from a matching clean installation or from the original bytes recorded in `SCPSL_MODPATCH`. ModLaunch verifies the original SHA-256 before using the recovered DLL. If recovery fails, use **Copy game files...** with a clean installation.

With **Check for updates** enabled, Launch checks [MelonLoader Standalone](https://github.com/AnomalyLabsIO/MelonLoader/releases/tag/standalone-latest) and [SCPSL.Modding Minimal](https://github.com/AnomalyLabsIO/SCPSL.Modding/releases/tag/snapshot-latest) independently. A loader fix only downloads the MelonLoader ZIP. Minimal updates the player and FastResources. Patch checks Minimal and leaves loader installation to Launch.

ModLaunch verifies and caches each component under `.modlaunch/tools`. If an update is unavailable, it can use the verified local copy. MelonLoader handles its own Cpp2IL and Unity downloads and can still need internet access to generate interop assemblies on first startup.

**FastResources** is checked by default in the GUI. The launcher remembers your choice for each game copy. Clicking **Launch** with it checked enables background audio loading for supported assets. The changes affect all launches of this game copy. Uncheck it and click **Launch** to undo them, or use **Unpatch**. Keep `SCPSL.FastResources.json` until restoration succeeds. If an asset has changed, resolve the reported conflict and retry the restore.

## Adding mods

Copy compatible files into the `Mods`, `Plugins`, `UserLibs` and `UserData` folders in your installation. The GUI can enable or disable detected mods.

## Command line

| Option | Behavior |
| --- | --- |
| `--modlaunch-cli` | Complete or verify the installation, launch SCP:SL and wait for exit. |
| `--modlaunch-gui` | Open the GUI. Starting the launcher without arguments also opens it. |
| `--modlaunch-backup` | Create or verify the retained backup and exit. |
| `--modlaunch-backup --modlaunch-patch` | Back up and patch in place without starting SCP:SL. |
| `--modlaunch-patch` | Patch in place using a valid existing backup. |
| `--modlaunch-restore` | Restore the retained game files and any FastResources changes, then exit. |
| `--modlaunch-fast-resources` / `--modlaunch-no-fast-resources` | Enable or restore FastResources during Launch. Omit both to keep the current choice. |
| `--modlaunch-check-updates` / `--modlaunch-no-check-updates` | Override the saved preference for Launch or Patch. |

Game arguments are forwarded during Launch. Put any literal launcher-style argument after `--`. Scripts using retired staged-launch flags receive an error.

## Downloads

- `SCPSL-ModLaunch.exe` is the single-file Windows x64 launcher. On a fresh install, leave **Check for updates** enabled so the first Launch can download ModPatch, MelonLoader and SCPSL.Modding Minimal. To update ModLaunch itself, replace only the EXE.
- `SCPSL-ModLaunch-win-x64.zip` includes the same launcher, all three extracted components, the README and license notices. The replacement player stays under `.modlaunch/tools` until ModLaunch has backed up the original `SCPSL.exe`.
- Each download has a matching `.sha256` file.

## Building

Run `./scripts/package.ps1` with PowerShell 7 and a .NET 8 or newer SDK. The script tests the project and writes both downloads and their checksums to `artifacts/release`. Use `-OutputDirectory` to choose a different destination. To build only the launcher, run `dotnet publish src/SCPSL.ModLaunch -c Release`.

CI (`CI=true` or `GITHUB_ACTIONS=true`) uses the [latest stable ModPatch release](https://github.com/AnomalyLabsIO/SCPSL-ModPatch/releases/latest) and the two rolling releases above. A local build checks each sibling project for a development ZIP and its SHA-256 sidecar.

| Component | Path relative to this repository |
| --- | --- |
| ModPatch | `../SCPSL-ModPatch/artifacts/release/SCPSL.ModPatch.dotnet6.0.zip` |
| MelonLoader | `../MelonLoader/Output/MelonLoader.win-x64.zip` |
| SCPSL.Modding | `../SCPSL.Modding/build/SCPSL.Modding.Minimal.win-x64.zip` |

Missing archives fall back individually to public releases. A missing or mismatched checksum on an existing local archive fails packaging. New installations with development components default to update checks off, so you can test local changes. Existing preferences take precedence.

## Linux Support

Linux support is experimental. Use the Windows build through Wine or Proton, with **Windows .NET 6 Desktop Runtime (x64), version 6.0.36 or later in the 6.0 series**, installed in the same prefix. Linux startup and gameplay have not yet been confirmed.


## Discord server

Join the community on [Discord](https://discord.gg/HVpmehSGBY).


## Libraries and tools

1. [SCPSL-ModPatch](https://github.com/AnomalyLabsIO/SCPSL-ModPatch) for game patching.
2. The [SCPSL.Modding loader fork](https://github.com/AnomalyLabsIO/MelonLoader) for loading mods.
3. [Tomlet](https://github.com/SamboyCoding/Tomlet) for MelonLoader configuration support.

See [third-party notices](THIRD_PARTY_NOTICES.md) for component licenses and source details. SCPSL-ModLaunch is licensed under [GPL-3.0-or-later](LICENSE) and is not affiliated with Northwood Studios or MelonLoader.
