# SCPSL-ModLaunch

A Windows launcher that installs mods for **SCP: Secret Laboratory** using SCPSL-ModPatch and the player, MelonLoader fork and FastResources tool from [SCPSL.Modding](https://github.com/AnomalyLabsIO/SCPSL.Modding).

Modded clients disable central authentication and the external anti-cheat. Patched clients can use the `host` command or connect to servers with `online_mode` disabled.

## Install and use

1. Install the Windows x64 .NET 6 Desktop Runtime, version 6.0.36 or later in the 6.0 series.
2. Download [`SCPSL-ModLaunch.exe`](https://github.com/AnomalyLabsIO/SCPSL-ModLaunch/releases) into an empty folder outside the Steam installation.
3. Run the launcher and choose your game's `SCPSL.exe`. ModLaunch checks the available space, copies the game into that folder and opens the launcher. If you already have a separate copy, put the launcher beside its `SCPSL.exe` and run it there.
4. Click **Launch** to get started.

If you start ModLaunch in the live Steam game folder or a subfolder, choose **No** at the warning to exit without making changes. **Yes** continues in that location.

> You can add SCPSL-ModLaunch.exe to your Steam library as a non-Steam game to start the game with mods from Steam.

**Launch** keeps verified originals under `.modlaunch`, patches the game and installs the matching loader. The player loads `MelonLoader/net6/MelonLoader.Bootstrap.dll` directly. ModLaunch moves any game-root `winhttp.dll` out of the way and saves a verified copy under `.modlaunch/proxy-history`. Leave the proxy out of the game directory.

**Copy game files...** updates an existing copy from a clean install. The picker starts in the last folder you copied from, or in the Steam installation if ModLaunch can find it. ModLaunch undoes its patches and FastResources changes, then copies only new or changed game files. It keeps your local player and mods in place. Click **Launch** to play with mods again.

**Unpatch** restores the original game files and undoes FastResources changes. It is available when ModLaunch detects a patched game. A previously patched standalone copy without a ModLaunch backup needs clean originals first.

The launcher includes a local distribution. With update checks enabled, it checks [SCPSL.Modding releases](https://github.com/AnomalyLabsIO/SCPSL.Modding/releases) and caches verified downloads for offline reuse. MelonLoader can still need internet access and extra time to download dependencies and generate interop assemblies on first startup.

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

- `SCPSL-ModLaunch.exe` is the single-file Windows x64 launcher.
- `SCPSL-ModLaunch-win-x64.zip` includes the same launcher, documentation and license notices.



## Linux Support

Linux support is experimental. Use the Windows build through Wine or Proton, with **Windows .NET 6 Desktop Runtime (x64), version 6.0.36 or later in the 6.0 series**, installed in the same prefix. Linux startup and gameplay have not yet been confirmed.


## Discord server

Join the community on [Discord](https://discord.gg/HVpmehSGBY).


## Libraries and tools

1. [SCPSL-ModPatch](https://github.com/AnomalyLabsIO/SCPSL-ModPatch) for game patching.
2. The [SCPSL.Modding loader fork](https://github.com/AnomalyLabsIO/MelonLoader) for loading mods.
3. [Tomlet](https://github.com/SamboyCoding/Tomlet) for MelonLoader configuration support.

See [third-party notices](THIRD_PARTY_NOTICES.md) for component licenses and source details. SCPSL-ModLaunch is licensed under [GPL-3.0-or-later](LICENSE) and is not affiliated with Northwood Studios or MelonLoader.
