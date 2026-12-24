# MelonLoader provenance

ModLaunch compiles `MelonGameVersionRange.cs` from the [Standalone loader](https://github.com/AnomalyLabsIO/MelonLoader). The source was the local `MelonLoader/Attributes/MelonGameVersionRange.cs` on top of `16671064`, including unpublished changes (SHA-256 `4D58BA8AF84D19F846AAD36E1991792E9CD0E22B3B0917E41B53567EEED1E99C`). The launcher uses a nullable-aware record in its own namespace and compares the three numeric components with `System.Version`. This keeps the launcher independent of the loader assembly. When updating the parser, compare both the normalized display and the match result with the loader's `MelonGameVersionAttribute` and `tests/GameVersion/RangeTests.cs`. See the [license](../../third-party-licenses/LICENSE-MelonLoader.md) and [notice](../../third-party-licenses/NOTICE-MelonLoader.txt).

The ZIPs here are historical fixtures for the retired loader. Current packages use the [SCPSL.Modding distribution](../SCPSL.Modding/PROVENANCE.md).

`MelonLoader-0.7.4.2677.x64.zip` is the historical `MelonLoader.Windows.x64.CI.Release-2677.zip` from the public alpha build. Its managed informational version identifies commit `0edd97318294298d4540a559634129cc1af2e810`. Bootstrap extracts its pinned compile references independently from its own copy of this archive. [Source revision](https://github.com/LavaGang/MelonLoader/commit/0edd97318294298d4540a559634129cc1af2e810) · [Bootstrap source](https://github.com/AnomalyLabsIO/SCPSL-Bootstrap)

| Artifact | SHA-256 |
| --- | --- |
| CI archive | `BD8848421271E776DD9CAB588F1846ED1C15B329085CDC8C758A4D42E79D17CF` |
| `winhttp.dll` | `09F02200AAF2C871C3C4B66D134A1D545E68DD68716B20A1CCF61674AA301981` |
| `MelonLoader/net6/MelonLoader.dll` | `A6C45B83303C2DE2202128D2BB5093A103B613869CCC5E184EF967A9EE646F39` |
| `MelonLoader/net6/Il2CppInterop.Generator.dll` | `32A2D39A5573AE2D0C746E267F6780D1289D03D3271B3795F2C4160875C153D0` |
| `Shared/PlayerSettings.6000.4.11f1.tpk` in the Bootstrap source | `7BF8DA9C85179C11BEE52140640C323354214E003D8B9204E975D354021C8980` |

`scripts/package.ps1` downloads and embeds the published `SCPSL.ML.Bootstrap.dll` and logs its assembly version and SHA-256. [Latest Bootstrap release](https://github.com/AnomalyLabsIO/SCPSL-Bootstrap/releases/latest)

The plugin embeds the shared TPK recovered from an existing bootstrap build. That package extends the stock `MelonLoader.Resources.classdata.tpk` with the Windows release layout for PlayerSettings (class 129). The layout came from the earlier ModPatch compatibility export's `unity_schemas/6000.4.11f1.json` entry (SHA-256 `A9513C3E6AF94E9B4B5D4F9E01FDF9E8EF81CACC16E9E511C1D0CBB08F3311A4`). The entry identifies the original Unity dump as `InfoJson/6000.4.11f1.json` (SHA-256 `8E1EC01207DD6D5D77C427ED7C9897AFC2EAB770C6F54187599529FF3F40049B`). [AssetRipper TypeTreeDumps](https://github.com/AssetRipper/TypeTreeDumps)

The vendored 2673 archive is a migration test fixture.
