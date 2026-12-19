# Runtime distribution

Both the offline ZIP and online setup install two independent packages under `.modlaunch/tools`.

[SCPSL.Modding snapshot-latest](https://github.com/AnomalyLabsIO/SCPSL.Modding/releases/tag/snapshot-latest) supplies `SCPSL.Modding.Minimal.win-x64.zip` for the player and FastResources. [MelonLoader standalone-latest](https://github.com/AnomalyLabsIO/MelonLoader/releases/tag/standalone-latest) supplies `MelonLoader.win-x64.zip`. ModLaunch installs the Windows IL2CPP files selected by SCPSL.Modding's packaging script, including the loader license and notice.

ModLaunch tracks each ZIP by SHA-256, verifies new downloads against the release asset digest or checksum, and requires agreement when both are supplied. Local builds prefer the corresponding development archives from the sibling projects. The extracted files and their hash inventories work offline. Older installations can also reuse a previously verified Full ZIP. The Full archive kept in this repository is a compatibility test fixture.
