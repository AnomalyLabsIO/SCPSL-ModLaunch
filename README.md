# SCPSL-ModLaunch

A Windows launcher that installs mods for **SCP: Secret Laboratory** using SCPSL-ModPatch and MelonLoader 0.7.4 alpha. The launcher stays beside `SCPSL.exe`. The game stays modded after exit until you choose **Restore originals**.

Modded clients disable central authentication and the external anti-cheat. Patched clients can use the `host` command or connect to servers with `online_mode` disabled.

## Install and use

1. Install the Windows x64 .NET 6 Desktop Runtime, version 6.0.36 or later in the 6.0 series.
2. Download `SCPSL-ModLaunch.exe` and put it beside `SCPSL.exe`. [Releases](https://github.com/AnomalyLabsIO/SCPSL-ModLaunch/releases)
3. Select **Launch** to back up and patch the game, install the loader and start SCP:SL. MelonLoader generates interop assemblies during game startup and may download dependencies on its first run. **Patch** backs up and patches the ModPatch inputs and exits. A later **Launch** finishes installing the loader.

**Restore originals** verifies the retained backup and restores the managed files, including the `winhttp.dll` proxy path. It asks before overwriting a file whose contents differ from both the backup and the recorded modded state. An unattended CLI reports those paths and exits. MelonLoader, settings and user mods stay installed. The backup mirrors the original paths under `.modlaunch/backup`.

**Launch** automatically upgrades a verified persistent MelonLoader 0.7.3 installation. If an older staged launcher left an active session, use that launcher's **Restore** action before switching.

**Check for updates** defaults to on and is saved per game directory. When enabled, the launcher checks the ModPatch engine and definition independently. A newer upstream version requires confirmation if it would overwrite locally edited files under `.modlaunch/tools`. The launcher checks for its own update after the game exits. Both update preferences allow downloads for missing generator dependencies.

The launcher checks the PE patch record in `GameAssembly.dll` before starting the game. A changed ModPatch version or definition restores the saved originals and reapplies the patch. If the installed engine cannot write the record, the launcher uses a compatible update when available, or installs its bundled engine. Existing patch definitions are kept during engine replacement.

The EXE embeds the local ModPatch beta compatibility export and the original MelonLoader `0.7.4.2673` CI archive for Windows x64. **Launch** installs `Plugins/SCPSL.ML.Bootstrap.dll`. The plugin supplies the game version for mod compatibility when the loader cannot read Unity `6000.4.11f1` PlayerSettings. During shutdown it restores UnityPlayer's `CloseHandle` import when it identifies the bundled alpha's console hook.

The [SCPSL.Bootstrap solution](SCPSL.Bootstrap/README.md) builds the MelonLoader plugin and a standalone BepInEx interop patcher.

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
| `--modlaunch-restore` | Restore the retained originals and exit. |
| `--modlaunch-check-updates` / `--modlaunch-no-check-updates` | Override the saved preference for Launch or Patch. |

Game arguments are forwarded during Launch. Put any literal launcher-style argument after `--`. Scripts using retired staged-launch flags receive an error.

## Downloads

- `SCPSL-ModLaunch.exe` is the single-file Windows x64 launcher.
- `SCPSL-ModLaunch-win-x64.zip` includes the same launcher, documentation and license notices.



## Linux Support

Linux support is experimental. Use the Windows build through Wine or Proton, with **Windows .NET 6 Desktop Runtime (x64), version 6.0.36 or later in the 6.0 series**, installed in the same prefix. Linux startup and gameplay have not yet been confirmed.


## Discord server

Join the community on [Discord](https://discord.gg/HVpmehSGBY).


## Used libraries/programs:

1. [SCPSL-ModPatch](https://github.com/AnomalyLabsIO/SCPSL-ModPatch) for game patching, based on the [original by hopperlopip / LostFire](https://github.com/hopperlopip/SCPSL-ModPatch).
2. [MelonLoader](https://github.com/LavaGang/MelonLoader) for loading mods.
3. [Il2CppDumper](https://github.com/Perfare/Il2CppDumper), [Cpp2IL](https://github.com/SamboyCoding/Cpp2IL), and [Il2CppInterop](https://github.com/BepInEx/Il2CppInterop) for preparing game assemblies.
4. [Tomlet](https://github.com/SamboyCoding/Tomlet) for MelonLoader configuration support.

See [third-party notices](THIRD_PARTY_NOTICES.md) for component licenses and source details. SCPSL-ModLaunch is licensed under [GPL-3.0-or-later](LICENSE) and is not affiliated with Northwood Studios or MelonLoader.
