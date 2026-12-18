# SCPSL.Modding distribution

The launcher embeds `SCPSL.Modding.win-x64.zip` and its matching `.sha256` sidecar from the local [SCPSL.Modding](https://github.com/AnomalyLabsIO/SCPSL.Modding) build. This snapshot came from a working tree with unpublished changes. Its checksum identifies the actual ZIP. The player, FastResources tool and [MelonLoader fork](https://github.com/AnomalyLabsIO/MelonLoader/tree/Standalone) travel together. The loader license and notice are in `MelonLoader/Documentation/` inside the ZIP.

For a new bundled build, replace both files in this directory with the output of SCPSL.Modding's `package.ps1`. ModLaunch packaging verifies the sidecar before embedding the files. No sibling checkout is required.

For online updates, attach the ZIP and sidecar with these same filenames to a stable GitHub release in `AnomalyLabsIO/SCPSL.Modding`. ModLaunch checks the latest release when updates are enabled. It verifies the release asset digest or checksum and requires agreement when both are supplied.
