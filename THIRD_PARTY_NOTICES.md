# Third-party components

SCPSL-ModLaunch is distributed under GPL-3.0-or-later. See `LICENSE`.

- **SCPSL-ModPatch** by hopperlopip / LostFire and contributors: the launcher embeds a verified local .NET 6 compatibility export from <https://github.com/AnomalyLabsIO/SCPSL-ModPatch>, a fork of <https://github.com/hopperlopip/SCPSL-ModPatch>. License: MIT. The same executable supports GUI and command line use. The binary package, exact source archive, and SHA-256 files are in `vendor/ModPatch/`. See `vendor/ModPatch/PROVENANCE.md` for the build identity. License notices are in the embedded ModPatch archive and the full distribution's `third-party-licenses/ModPatch/`.
- **Il2CppDumper** by Perfare and its contributors is used by the bundled ModPatch. The ModPatch archive carries its MIT license. [Upstream](https://github.com/Perfare/Il2CppDumper)
- **MelonLoader** by LavaGang and its contributors. The launcher embeds the original Windows x64 alpha build `0.7.4.2673`. `SCPSL.ML.Bootstrap` embeds a class package derived from this build with a corrected PlayerSettings mapping for Unity `6000.4.11f1`. The embedded archive carries its component notices and licenses. License is Apache-2.0. Build inputs are listed in `vendor/MelonLoader/PROVENANCE.md` and included in the full distribution as `third-party-licenses/MelonLoader-PROVENANCE.md`. [Source revision](https://github.com/LavaGang/MelonLoader/commit/c2d69ba1aeccbd365b9d01fb9f08fc4c7e64098d)
- **.NET** by Microsoft and its contributors: the launcher, adapter, and bundled ModPatch do not embed a runtime. ModPatch requires the Windows x64 .NET 6 Desktop Runtime, which also supplies the .NET 6 Runtime used by the launcher and adapter. The launcher reuses the host's .NET 6 installation for MelonLoader and adapter child processes, with runtime settings scoped to those processes. Upstream: <https://github.com/dotnet/runtime>. License: MIT and the runtime's third-party notices.
- **Tomlet** by Samboy063 and its contributors: used to preserve TOML configuration values and comments. Upstream: <https://github.com/SamboyCoding/Tomlet>. License: MIT.
- **Iced**: x86/x64 decoder used by the ModPatch CLI. Upstream: <https://github.com/icedland/iced>. License: MIT.
- **Newtonsoft.Json** and **Newtonsoft.Json.Bson**: JSON support used by the ModPatch CLI's strict manifest reader and its dependencies. Upstream: <https://github.com/JamesNK/Newtonsoft.Json> and <https://github.com/JamesNK/Newtonsoft.Json.Bson>. License: MIT.
- **Microsoft ASP.NET Web API Client**: HTTP formatting support included in the unified ModPatch build. Upstream: <https://github.com/aspnet/AspNetWebStack>. License: Microsoft .NET Library license; see the accompanying `NET_Library_EULA_ENU.txt` notice.
- **Unity clean launchers**: included in the ModPatch package for supported Unity versions. See `third-party-licenses/ModPatch/Unity/NOTICE.txt` in the full distribution or `licenses/Unity/NOTICE.txt` in the embedded ModPatch archive for attribution and the applicable software terms.
- **Cpp2IL** is obtained by MelonLoader during game startup. Its distribution retains its license notices. [Upstream](https://github.com/SamboyCoding/Cpp2IL)
- **Il2CppInterop** by BepInEx and contributors is shipped in the MelonLoader CI distribution under LGPL-3.0. [Upstream](https://github.com/BepInEx/Il2CppInterop)

Game files and generated game assemblies are not part of this project's source or release artifacts. They remain in the user's installation or private cache.

When distributing modified binaries, distribute the corresponding source and retain the applicable upstream license notices. Publishing a release is an explicit maintainer operation; the build workflow only uploads build artifacts.
