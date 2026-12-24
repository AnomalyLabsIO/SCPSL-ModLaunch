# SCPSL-ModLaunch

A Windows launcher that installs mods for **SCP: Secret Laboratory** using SCPSL-ModPatch, the [MelonLoader fork](https://github.com/AnomalyLabsIO/MelonLoader) and the player and FastResources tool from [SCPSL.Modding](https://github.com/AnomalyLabsIO/SCPSL.Modding).

Modded clients disable central authentication and the external anti-cheat. Patched clients can use the `host` command or connect to servers with `online_mode` disabled.

## Install and use

1. Install the Windows x64 .NET 6 Desktop Runtime, version 6.0.36 or later in the 6.0 series.
2. From [Releases](https://github.com/AnomalyLabsIO/SCPSL-ModLaunch/releases), save `SCPSL-ModLaunch.exe` in an empty folder outside Steam for online setup, or extract the entire `SCPSL-ModLaunch-win-x64.zip` there for offline setup. Keep the `.modlaunch` folder beside the EXE.
3. Run the launcher and choose your game's `SCPSL.exe`. ModLaunch checks the available space, copies the game into that folder and opens the launcher. If you already have a separate copy, put the launcher beside its `SCPSL.exe` and run it there.
4. Click **Launch** to get started.

If you start ModLaunch in the live Steam game folder or a subfolder, choose **No** at the warning to exit without making changes. **Yes** continues in that location.

> You can add SCPSL-ModLaunch.exe to your Steam library as a non-Steam game to start the game with mods from Steam.

**Launch** keeps verified originals under `.modlaunch`, patches the game and starts it with the selected loader. It reuses verified local packages and fetches missing components as needed. Pressing Enter also launches without requesting upgrades.

With the default standalone MelonLoader, Launch and Update and launch can recover from a failed ModPatch attempt. ModLaunch logs the error, verifies the restored game files and checks for the SCP:SL compatibility layer. It passes `--skip-patch` to the player for that launch only. The layer must complete the required offline setup before play. The next launch retries ModPatch. **Unpatch** can undo the installation after a runtime fallback.

If the layer is missing and cannot be installed, reinstall the full SCPSL-ModLaunch ZIP. Upstream MelonLoader and the Patch action require a successful patch. Unexplained file changes, damaged backups and cancelled operations still stop startup.

**Update and launch** is the button beside Launch. On startup and refresh, ModLaunch checks release metadata in the background without downloading packages. A spinning wheel means the check is running. A download arrow means an update, installation or repair is available. A warning means a check failed. A checkmark means everything is current. Hover over the button for details. Launch works independently of this check.

Click the button to check again, update the selected components and start the game. If a previous installation was interrupted, ModLaunch first finishes and verifies the recorded versions, then checks for updates in the same launch. ModPatch and its patch definitions are checked separately. A launcher update is staged before the game starts and installed after it exits. This also works for older shortcuts that start the launcher under `.modlaunch`.

**Copy game files...** updates or repairs an existing copy directly from a clean install, even if Launch or Unpatch fails. You can repair a copy in runtime fallback, but you cannot use it as a source while it still has a replacement player or pending recovery. The picker starts in the last folder you copied from, or in the Steam installation if ModLaunch can find it. ModLaunch copies only new or changed files, keeps your local player and mods in place, and archives the old FastResources receipt after replacing the audio assets. Click **Launch** to play with mods again.

**Unpatch** restores the retained game files and undoes FastResources changes. If audio restoration fails after the game files are restored, the launcher shows **Audio restore pending**. Keep `SCPSL.FastResources.json`, resolve the reported conflict and click **Unpatch** again or rerun `--modlaunch-restore`.

For an older standalone patch, Launch and Unpatch can recover `GameAssembly.dll` from a matching clean installation or from the original bytes recorded in `SCPSL_MODPATCH`. ModLaunch verifies the original SHA-256 before using the recovered DLL. If recovery fails, use **Copy game files...** with a clean installation.

ModLaunch verifies and caches each component under `.modlaunch/tools`. If an update is unavailable, it can use the verified local copy. MelonLoader handles its own Cpp2IL and Unity downloads and can still need internet access to generate interop assemblies on first startup.

## Launcher settings

The GUI and command line read the same `.modlaunch/settings.json` in each game copy. After setup, edit these fields or create the file with the defaults below. Keep any other settings already present. Click **Refresh** or press **F5** to reload settings, game details and mods while the window is open.

```json
{
  "loaderMode": "Standalone",
  "enableFastResources": true
}
```

- `Standalone` is the default. The [standalone loader](https://github.com/AnomalyLabsIO/MelonLoader/releases/tag/standalone-latest) and [SCPSL.Modding Minimal](https://github.com/AnomalyLabsIO/SCPSL.Modding/releases/tag/snapshot-latest) update independently. Minimal supplies the player and FastResources. The player loads `MelonLoader/net6/MelonLoader.Bootstrap.dll` directly.
- `Upstream` uses [upstream MelonLoader v0.7.5](https://github.com/LavaGang/MelonLoader/releases/tag/v0.7.5) with `winhttp.dll` and ModPatch’s matching clean Unity player for troubleshooting. ModLaunch installs only the SCP:SL compatibility layer from the standalone bundle alongside upstream. Update and launch checks both LavaGang’s stable releases and the standalone bundle for that layer. ModLaunch restores FastResources changes first and remembers your preference for switching back.

For both loaders, ModPatch corrects Unity’s displayed game version in `SCPSL_Data/globalgamemanagers` when needed. An older standalone installation is patched again once to apply this change. Standalone keeps the original IL2CPP metadata file. Upstream requires ModPatch to normalize its version header.

Both loaders read `GameCore.Version` before checking plugins and mods. On upstream the layer also installs offline HTTP handling when SL-AC is absent. Runtime patch fallback requires the standalone loader and leaves the original Unity version field untouched. If the startup banner says `UNKNOWN` or shows an older version, check the later `GameCore.Version` line in `MelonLoader/Latest.log` for the value used by mod compatibility checks.

ModLaunch removes the other loader’s entry point before activation and keeps displaced files in `.modlaunch/runtime-history` or `.modlaunch/proxy-history`. Switching can trigger interop assembly regeneration.

**FastResources** enables background audio loading for supported assets on standalone launches. Set `enableFastResources` to `false` and launch to undo the changes, or use **Unpatch**. Keep `SCPSL.FastResources.json` until restoration succeeds. If an asset has changed, resolve the reported conflict and retry the restore.

## Adding mods

Click **Open Mods folder** to open this game copy’s `Mods` directory, creating it if needed. After adding or removing mods, press **F5** to refresh the list. Use the checkboxes to enable or disable detected mods. Put plugins, libraries and user data in `Plugins`, `UserLibs` and `UserData` respectively.

**Supported Game Version** compares the recorded game version with each mod’s declarations. Hover over a row for the individual checks. Green means the declared checks match, red means at least one disagrees, and neutral text means the result is unknown. These checks leave the mod’s enabled state alone.

- Standalone expands `MelonGameVersion` ranges. For example, `^14.2.7` means `>=14.2.7 <15.0.0`. Upstream 0.7.5 and older Standalone builds with exact matching compare the original text. An empty MelonLoader declaration allows all versions.
- The optional Anomaly `SupportedGameVersion` attribute has its own syntax. A trailing caret in `14.2.7^` accepts later patches in 14.2, starting at 14.2.7. Repeating either attribute provides alternatives within that check.

## Command line

For a single launch with upstream MelonLoader and FastResources off, run `SCPSL-ModLaunch.exe --new-melonloader=false --fast-resources=false`. Overrides leave the saved preferences unchanged. Installed files persist until a later launch changes them or you unpatch.

| Option | Behavior |
| --- | --- |
| `--modlaunch-cli` | Complete or verify the installation, launch SCP:SL and wait for exit. |
| `--modlaunch-gui` | Open the GUI. Starting the launcher without arguments also opens it. |
| `--modlaunch-backup` | Create or verify the retained backup and exit. |
| `--modlaunch-backup --modlaunch-patch` | Back up and patch in place without starting SCP:SL. |
| `--modlaunch-patch` | Patch in place using a valid existing backup. |
| `--modlaunch-restore` | Restore the retained game files and any FastResources changes, then exit. |
| `--fast-resources=true` / `--fast-resources=false` | Apply or restore FastResources during Launch. Enabling it requires standalone. Omit to use the saved preference. |
| `--new-melonloader=true` / `--new-melonloader=false` | Use standalone or upstream MelonLoader for this Launch or Patch. |
| `--modlaunch-fast-resources` / `--modlaunch-no-fast-resources` | Equivalent to `--fast-resources=true` / `--fast-resources=false`. |
| `--modlaunch-loader=standalone` / `--modlaunch-loader=upstream` | Equivalent to `--new-melonloader=true` / `--new-melonloader=false`. |
| `--modlaunch-check-updates` | Check for updates before Launch or Patch. Patch only prepares the player and game files. |
| `--modlaunch-no-check-updates` | Use local ModLaunch components only, even if a required package is missing. |

Game arguments are forwarded during Launch. Put any literal launcher-style argument after `--`. ModLaunch reserves `--skip-patch` and removes any supplied copies, even after `--`. Scripts using retired staged-launch flags receive an error.

## Downloads

- `SCPSL-ModLaunch.exe` is the single-file Windows x64 launcher. First Launch downloads ModPatch and the components for the selected loader.
- `SCPSL-ModLaunch-win-x64.zip` includes the same launcher, ModPatch, both loaders, SCPSL.Modding Minimal, the README and license notices. The player and inactive loader stay under `.modlaunch/tools` until needed.
- Each download has a matching `.sha256` file.

## Building

Run `./scripts/package.ps1` with PowerShell 7 and a .NET 8 or newer SDK. The script tests the project and writes both downloads and their checksums to `artifacts/release`. Use `-OutputDirectory` to choose a different destination. To build only the launcher, run `dotnet publish src/SCPSL.ModLaunch -c Release`.

CI (`CI=true` or `GITHUB_ACTIONS=true`) uses the [latest stable ModPatch release](https://github.com/AnomalyLabsIO/SCPSL-ModPatch/releases/latest) and the two rolling releases above. Both CI and local packaging fetch and verify the pinned LavaGang v0.7.5 x64 release. A local build checks each sibling project for a development ZIP and its SHA-256 sidecar.

| Component | Path relative to this repository |
| --- | --- |
| ModPatch | `../SCPSL-ModPatch/artifacts/release/SCPSL.ModPatch.dotnet6.0.zip` |
| MelonLoader | `../MelonLoader/Output/MelonLoader.win-x64.zip` |
| SCPSL.Modding | `../SCPSL.Modding/build/SCPSL.Modding.Minimal.win-x64.zip` |

Missing archives fall back individually to public releases. A missing or mismatched checksum on an existing local archive fails packaging. Use Launch to keep local development builds in place.

## Linux Support

Linux support is experimental. Use the Windows build through Wine or Proton, with **Windows .NET 6 Desktop Runtime (x64), version 6.0.36 or later in the 6.0 series**, installed in the same prefix. Linux startup and gameplay have not yet been confirmed.


## Discord server

Join the community on [Discord](https://discord.gg/HVpmehSGBY).


## Libraries and tools

1. [SCPSL-ModPatch](https://github.com/AnomalyLabsIO/SCPSL-ModPatch) for game patching.
2. The [SCPSL.Modding loader fork](https://github.com/AnomalyLabsIO/MelonLoader) for loading mods.
3. [Tomlet](https://github.com/SamboyCoding/Tomlet) for MelonLoader configuration support.

See [third-party notices](THIRD_PARTY_NOTICES.md) for component licenses and source details. SCPSL-ModLaunch is licensed under [GPL-3.0-or-later](LICENSE) and is not affiliated with Northwood Studios or MelonLoader.
