# MelonLoader provenance

`MelonLoader-0.7.4.2673.x64.zip` is the supplied `MelonLoader.Windows.x64.CI.Release.zip` from the public MelonLoader alpha CI build. Its managed informational version identifies commit `c2d69ba1aeccbd365b9d01fb9f08fc4c7e64098d`. The archive retains the upstream component licenses and notices. [Source revision](https://github.com/LavaGang/MelonLoader/commit/c2d69ba1aeccbd365b9d01fb9f08fc4c7e64098d)

| Artifact | SHA-256 |
| --- | --- |
| CI archive | `6B9517411A84A2C9DF7277C46A33AE1E10842CBF0F06AD7A51DBB4DE8762F920` |
| `winhttp.dll` | `CAFCA9BBD0EAF75FD35009524F6E5C9676E4C6A10C7FB1A908B09A55D3592E26` |
| `MelonLoader/net6/MelonLoader.dll` | `C90D48A04E24E56AB535A25C8A941F8A26CB0FC31549053E09B37E4E6BF428C9` |
| `MelonLoader/net6/Il2CppInterop.Generator.dll` | `32A2D39A5573AE2D0C746E267F6780D1289D03D3271B3795F2C4160875C153D0` |
| `../SCPSL.Bootstrap/Shared/PlayerSettings.6000.4.11f1.tpk` (relative to the ModLaunch root) | `7BF8DA9C85179C11BEE52140640C323354214E003D8B9204E975D354021C8980` |

`scripts/package.ps1` embeds the stock archive and builds `SCPSL.ML.Bootstrap.dll`. The plugin embeds the shared TPK recovered from an existing bootstrap build. That package extends the stock `MelonLoader.Resources.classdata.tpk` with the Windows release layout for PlayerSettings (class 129). The layout came from the earlier ModPatch compatibility export's `unity_schemas/6000.4.11f1.json` entry (SHA-256 `A9513C3E6AF94E9B4B5D4F9E01FDF9E8EF81CACC16E9E511C1D0CBB08F3311A4`). The entry identifies the original Unity dump as `InfoJson/6000.4.11f1.json` (SHA-256 `8E1EC01207DD6D5D77C427ED7C9897AFC2EAB770C6F54187599529FF3F40049B`). [AssetRipper TypeTreeDumps](https://github.com/AssetRipper/TypeTreeDumps)

The plugin build extracts its assembly references from the pinned MelonLoader archive using `scripts/extract-melonloader-references.ps1`. The launcher installs the original managed loader from that archive.
