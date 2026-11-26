# ModPatch provenance

ModLaunch embeds the Windows x64, framework-dependent .NET 6 compatibility export from the local AnomalyLabsIO/SCPSL-ModPatch checkout. It contains the Unity `6000.4.11f1` clean launcher, matching patch definitions, and PE patch-record support. The checkout was based on `9c89c65a3192d7247b51044ce97eccf6aafb21ff` and had local changes, including version `3.1.0`, the package capability declaration, and the updated schema 1 writer. Use the exact source archive to reproduce the export.

| Artifact | SHA-256 |
| --- | --- |
| `SCPSL.ModPatch.dotnet6.0.zip` | `3B42545D03D8C6174FECAC8763F50F64662AAF15E60F94D91158210C1EB1DDC8` |
| `SCPSL.ModPatch.sources.6d8d6f932215.zip` | `6D8D6F9322151728397E6D5F170D836535FE60E613CC9A8B9D14E2D502BF1EBE` |
| `ModPatchResourceReader.cs` | `910658F9424B0C700C9C0FEEE956033A32EE53E6082FDB0A5189B3998E708282` |

The binary archive contains `SCPSL ModPatch.exe`, `patchinfo.json`, clean launchers, notices, and a schema 2 `bundle.json` inventory with the `gameassembly-patch-record-v1` capability. Packaging checks both SHA-256 sidecars, the source archive identity, each binary archive member, and the linked reader against its source archive entry.

Rebuild with `scripts/package.ps1 -Package Compatibility` from the exported source using PowerShell 7 and a .NET 10 SDK. Pass the base revision from `bundle.json` as `-SourceRevision`. Import another verified pair with ModLaunch's `scripts/import-modpatch.ps1 -PackageDirectory <export>`. ModPatch is MIT-licensed. [AnomalyLabs fork](https://github.com/AnomalyLabsIO/SCPSL-ModPatch) · [Original project](https://github.com/hopperlopip/SCPSL-ModPatch)

ModLaunch invokes ModPatch in place with `--metadata-mode write --bundle-version-mode correct`. It validates the recorded methods, definition indices and actual method/version byte ranges alongside the CLI outcomes and file hashes. Standard method records include `fileOffset`, `beforeHex`, and `afterHex` for the full overwritten range, including NOP padding. New records omit the legacy `verified` marker. A definition revision can advance independently of the engine. The MelonLoader bootstrap builds with its own shared TPK.

The package's `licenses/` directory documents its dependencies and clean launchers. The launcher carries those notices inside the embedded ModPatch archive. The full ZIP also includes them under `third-party-licenses/ModPatch/`.
