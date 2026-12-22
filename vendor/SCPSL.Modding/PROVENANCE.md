# Runtime distribution

The offline ZIP includes both loader choices under `.modlaunch/tools`. Online setup downloads the packages needed for the selected loader.

[SCPSL.Modding snapshot-latest](https://github.com/AnomalyLabsIO/SCPSL.Modding/releases/tag/snapshot-latest) supplies `SCPSL.Modding.Minimal.win-x64.zip` for the player and FastResources. [MelonLoader standalone-latest](https://github.com/AnomalyLabsIO/MelonLoader/releases/tag/standalone-latest) supplies `MelonLoader.win-x64.zip`. ModLaunch installs the Windows IL2CPP files selected by SCPSL.Modding's packaging script, including the loader license and notice.

The upstream option uses [LavaGang's Windows x64 runtime](https://github.com/LavaGang/MelonLoader/releases/tag/v0.7.5), its proxy and the matching clean player from ModPatch. Only `Northwood_SCPSL_Il2Cpp.dll` is installed from the standalone loader bundle in this mode. It reads `GameCore.Version` before registration. ModLaunch tracks the upstream and standalone archives separately.

ModLaunch tracks each ZIP by SHA-256, verifies new downloads against the release asset digest or checksum, and requires agreement when both are supplied. Local builds prefer the corresponding development archives from the sibling projects. The extracted files and their hash inventories work offline. Older standalone installations can also reuse a previously verified Full ZIP. The Full archive kept in this repository is a compatibility test fixture.
