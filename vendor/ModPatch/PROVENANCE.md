# ModPatch provenance

ModLaunch embeds the Windows x64, framework-dependent .NET 6 compatibility export from the local AnomalyLabsIO/SCPSL-ModPatch checkout. It contains the Unity `6000.4.11f1` clean launcher and matching patch definitions. The checkout was based on `5dcd2f8845a9a0010c228d341fc7272dd376542d` and had local changes. Use the exact source archive to reproduce the export.

| Artifact | SHA-256 |
| --- | --- |
| `SCPSL.ModPatch.dotnet6.0.zip` | `C320E3940AFABE5A504E2594D5AA6B62EF31981266FE0E0C530018BBC13365C3` |
| `SCPSL.ModPatch.sources.9f2be186e6b5.zip` | `9F2BE186E6B53D6D16BB2124D67FE8D5FA0C1B2AEBB8B4EDBEC61972FD2E7B3A` |

The binary archive contains `SCPSL ModPatch.exe`, `patchinfo.json`, clean launchers, notices, and a schema 2 `bundle.json` inventory. Packaging checks both SHA-256 sidecars, the source archive identity recorded in the bundle, and each member of the binary archive. The source archive contains the corresponding fork source, dependencies, manifests, clean launchers, tests, and packaging script.

Rebuild with `scripts/package.ps1 -Package Compatibility` from the exported source using PowerShell 7 and a .NET 10 SDK. Pass the base revision from `bundle.json` as `-SourceRevision`. Import another verified pair with ModLaunch's `scripts/import-modpatch.ps1 -PackageDirectory <export>`. ModPatch is MIT-licensed. [AnomalyLabs fork](https://github.com/AnomalyLabsIO/SCPSL-ModPatch) · [Original project](https://github.com/hopperlopip/SCPSL-ModPatch)

ModLaunch invokes ModPatch in place with `--metadata-mode write --bundle-version-mode correct`. It validates the reported profile, patch outcomes, actual file hashes, and profile-selected metadata header. ModPatch reads stripped PlayerSettings with an in-memory schema and preserves the stripped asset format. For Unity 6000.4.11f1, packaging also adds the verified PlayerSettings mapping to the stock MelonLoader 0.7.3 class package. ModLaunch selects that managed loader for this Unity version. A definition revision can advance independently of the engine. Installed tool edits remain in use until the user confirms a conflicting upstream replacement.

The package's `licenses/` directory documents its dependencies and clean launchers. The launcher carries those notices inside the embedded ModPatch archive. The full ZIP also includes them under `third-party-licenses/ModPatch/`.
