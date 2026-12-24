# Third-party components

SCPSL-ModLaunch is distributed under GPL-3.0-or-later. See `LICENSE`.

- ModLaunch includes an adapted version of the Apache-2.0 game version range parser from the [MelonLoader fork](https://github.com/AnomalyLabsIO/MelonLoader). The launcher embeds the [license](third-party-licenses/LICENSE-MelonLoader.md) and [notice](third-party-licenses/NOTICE-MelonLoader.txt).
- **SCPSL-ModPatch** by hopperlopip / LostFire and contributors supplies the MIT-licensed [.NET 6 compatibility package](https://github.com/AnomalyLabsIO/SCPSL-ModPatch), a fork of [SCPSL-ModPatch](https://github.com/hopperlopip/SCPSL-ModPatch). The offline ZIP and online setup store its executable, pattern definition, inventory and licenses under `.modlaunch/tools/ModPatch/`. The launcher compiles the MIT-licensed patch record reader from `vendor/ModPatch/`.
- **Il2CppDumper** by Perfare and its contributors is used by ModPatch. The ModPatch archive carries its MIT license. [Upstream](https://github.com/Perfare/Il2CppDumper)
- **[SCPSL.Modding Minimal](https://github.com/AnomalyLabsIO/SCPSL.Modding)** supplies the player and FastResources. The separate [MelonLoader fork](https://github.com/AnomalyLabsIO/MelonLoader) is based on [MelonLoader](https://github.com/LavaGang/MelonLoader) by LavaGang and contributors. The loader license and notice are in `MelonLoader/Documentation/` in its extracted package and installed runtime. See `third-party-licenses/MelonLoader-PROVENANCE.md` in the offline ZIP.
- **[Upstream MelonLoader](https://github.com/LavaGang/MelonLoader/releases/tag/v0.7.5)** by LavaGang and contributors supplies the optional x64 proxy and Windows IL2CPP runtime. Its package retains `MelonLoader/Documentation/LICENSE.md` and `MelonLoader/Documentation/NOTICE.txt` alongside the runtime.
- **[.NET](https://github.com/dotnet/runtime)** by Microsoft and its contributors supplies the Windows x64 .NET 6 Desktop Runtime required by ModLaunch and ModPatch. MelonLoader uses the same .NET 6 installation. See the MIT license and the runtime’s third-party notices.
- **Tomlet** by Samboy063 and its contributors: used to preserve TOML configuration values and comments. Upstream: <https://github.com/SamboyCoding/Tomlet>. License: MIT.
- **Iced**: x86/x64 decoder used by the ModPatch CLI. Upstream: <https://github.com/icedland/iced>. License: MIT.
- **Newtonsoft.Json** and **Newtonsoft.Json.Bson**: JSON support used by the ModPatch CLI's strict manifest reader and its dependencies. Upstream: <https://github.com/JamesNK/Newtonsoft.Json> and <https://github.com/JamesNK/Newtonsoft.Json.Bson>. License: MIT.
- **Microsoft ASP.NET Web API Client**: HTTP formatting support included in the unified ModPatch build. Upstream: <https://github.com/aspnet/AspNetWebStack>. License: Microsoft .NET Library license; see the accompanying `NET_Library_EULA_ENU.txt` notice.
- **Unity clean launchers** are included in the ModPatch package for supported Unity versions. See `.modlaunch/tools/ModPatch/licenses/Unity/NOTICE.txt` for attribution and the applicable terms.
- **Cpp2IL** is obtained by MelonLoader during game startup. Its distribution retains its license notices. [Upstream](https://github.com/SamboyCoding/Cpp2IL)
- **Il2CppInterop** by BepInEx and contributors is shipped with MelonLoader under LGPL-3.0. [Upstream](https://github.com/BepInEx/Il2CppInterop)

The retail game data and generated game assemblies are excluded from this project's source and release artifacts. They remain in the user's installation or private cache.

When distributing modified binaries, distribute the corresponding source and retain the applicable upstream license notices. The build workflow attaches the downloads to stable releases published by maintainers.
