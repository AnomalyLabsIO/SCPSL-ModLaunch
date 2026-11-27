#Requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [switch]$SkipTests,
    [string]$NuGetSource,
    [string]$ReleaseVersion
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'modpatch-package.ps1')
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$bootstrapRoot = Join-Path (Split-Path -Parent $projectRoot) 'SCPSL.Bootstrap'
$bootstrapProject = Join-Path $bootstrapRoot 'SCPSL.ML.Bootstrap/SCPSL.ML.Bootstrap.csproj'
if (-not (Test-Path -LiteralPath $bootstrapProject -PathType Leaf)) {
    throw "Bootstrap project not found at '$bootstrapProject'. Place SCPSL.Bootstrap next to the ModLaunch checkout."
}
$artifactRoot = Join-Path $projectRoot 'artifacts'
$stageRoot = Join-Path $artifactRoot ('staging/' + [guid]::NewGuid().ToString('N'))
$adapterStage = Join-Path $stageRoot 'adapter'
$pluginStage = Join-Path $stageRoot 'plugin'
$pluginIntermediate = Join-Path $stageRoot 'plugin-obj'
$launcherStage = Join-Path $stageRoot 'launcher'
$releaseStage = Join-Path $stageRoot 'release'
$releaseRoot = Join-Path $artifactRoot 'release'
$bundlePath = Join-Path $artifactRoot 'adapter-bundled.zip'
$melonArchiveRelativePath = 'vendor/MelonLoader/MelonLoader-0.7.4.2677.x64.zip'
$melonArchivePath = Join-Path $projectRoot $melonArchiveRelativePath
$bootstrapMelonArchivePath = Join-Path $bootstrapRoot $melonArchiveRelativePath
$melonExpectedHash = 'BD8848421271E776DD9CAB588F1846ED1C15B329085CDC8C758A4D42E79D17CF'
foreach ($archivePath in $melonArchivePath, $bootstrapMelonArchivePath) {
    if (-not (Test-Path -LiteralPath $archivePath -PathType Leaf) -or
        (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash -ne $melonExpectedHash) {
        throw "The MelonLoader archive at '$archivePath' must match the pinned 0.7.4.2677 Windows x64 CI build."
    }
}


# A published tag must describe the actual EXE version, not just its download URL.
if ($ReleaseVersion) {
    if ($ReleaseVersion -cnotmatch '^v?[0-9]+\.[0-9]+\.[0-9]+(?:\.[0-9]+)?$') {
        throw 'ReleaseVersion must be a stable numeric tag such as v0.1.1.'
    }
    $ReleaseVersion = $ReleaseVersion.TrimStart('v')
    $parsedVersion = [version]$ReleaseVersion
    if (@($parsedVersion.Major, $parsedVersion.Minor, $parsedVersion.Build, $parsedVersion.Revision).Where({ $_ -gt 65535 }).Count) {
        throw 'Release version components must fit Windows file-version fields (0-65535).'
    }
}

function Invoke-DotNet {
    param([string[]]$DotNetArgs)
    if ($NuGetSource) { $DotNetArgs += @("-p:RestoreSources=$NuGetSource", '-p:NuGetAudit=false') }
    if ($ReleaseVersion) { $DotNetArgs += "-p:Version=$ReleaseVersion" }
    & dotnet @DotNetArgs
    if ($LASTEXITCODE -ne 0) { throw "dotnet failed with exit code $LASTEXITCODE" }
}

New-Item -ItemType Directory -Path $adapterStage, $launcherStage, $releaseStage, $releaseRoot -Force | Out-Null
Push-Location $projectRoot
try {
    if (-not $SkipTests) {
        Invoke-DotNet @('test', 'tests/SCPSL.ModLaunch.Tests/SCPSL.ModLaunch.Tests.csproj', '-c', $Configuration)
    }
    $publishOptions = @('-c', $Configuration, '-r', 'win-x64', '--self-contained', 'false',
        '-p:PublishSingleFile=true', '-p:EnableCompressionInSingleFile=false',
        '-p:IncludeNativeLibrariesForSelfExtract=true', '-p:DebugType=None', '-p:DebugSymbols=false')
    Invoke-DotNet (@('publish', 'src/SCPSL.ModLaunch.ModPatch.Headless/SCPSL.ModLaunch.ModPatch.Headless.csproj', '-o', $adapterStage) + $publishOptions)
    if (-not (Test-Path -LiteralPath (Join-Path $adapterStage 'SCPSL-ModLaunch.ModPatch.Headless.exe'))) {
        throw 'The adapter publish did not produce SCPSL-ModLaunch.ModPatch.Headless.exe.'
    }
    Copy-Item -LiteralPath (Join-Path $projectRoot 'LICENSE') -Destination $adapterStage
    Copy-Item -LiteralPath (Join-Path $projectRoot 'THIRD_PARTY_NOTICES.md') -Destination $adapterStage
    Copy-Item -LiteralPath (Join-Path $projectRoot 'third-party-licenses') -Destination $adapterStage -Recurse

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $modPatchVendor = Join-Path $projectRoot 'vendor/ModPatch'
    $modPatchPackage = Get-ModPatchPackage -Directory $modPatchVendor
    $recordReader = Join-Path $modPatchVendor 'ModPatchResourceReader.cs'
    if ((Get-FileHash -LiteralPath $recordReader -Algorithm SHA256).Hash -ne $modPatchPackage.ReaderSha256) {
        throw 'The vendored ModPatch PE record reader differs from the corresponding source archive. Reimport the verified package.'
    }
    if ('unity-type-tree-embedding' -cin $modPatchPackage.Identity.capabilities) {
        throw 'The packaged ModPatch engine must preserve stripped assets.'
    }
    if ('clean_launchers/6000.4.11f1/SCPSL.exe' -cnotin $modPatchPackage.Identity.files.relativePath) {
        throw 'The ModPatch package must contain the verified Unity 6000.4.11f1 clean launcher.'
    }
    $modPatchArchive = $modPatchPackage.ArchivePath
    $modPatchStage = Join-Path $stageRoot 'ModPatch'
    [IO.Compression.ZipFile]::ExtractToDirectory($modPatchArchive, $modPatchStage)
    Invoke-DotNet @('build', $bootstrapProject, '-c', $Configuration, '-o', $pluginStage,
        "-p:BaseIntermediateOutputPath=$pluginIntermediate/")
    $pluginPath = Join-Path $pluginStage 'SCPSL.ML.Bootstrap.dll'
    if (-not (Test-Path -LiteralPath $pluginPath -PathType Leaf)) { throw 'The SCP:SL MelonLoader plugin was not built.' }
    $uniqueBundle = Join-Path $stageRoot 'adapter-bundled.zip'
    [IO.Compression.ZipFile]::CreateFromDirectory($adapterStage, $uniqueBundle, [IO.Compression.CompressionLevel]::Optimal, $false)
    Copy-Item -LiteralPath $uniqueBundle -Destination $bundlePath -Force
    Invoke-DotNet (@('publish', 'src/SCPSL.ModLaunch/SCPSL.ModLaunch.csproj', '-o', $launcherStage, "-p:AdapterBundlePath=$bundlePath",
        "-p:ModPatchBundlePath=$modPatchArchive", "-p:MelonLoaderBundlePath=$melonArchivePath",
        "-p:BootstrapPluginPath=$pluginPath") + $publishOptions)
    $launcherExe = Join-Path $launcherStage 'SCPSL-ModLaunch.exe'
    if (-not (Test-Path -LiteralPath $launcherExe)) { throw 'The launcher publish did not produce SCPSL-ModLaunch.exe.' }
    if ($ReleaseVersion) {
        $actualVersion = [version][Diagnostics.FileVersionInfo]::GetVersionInfo($launcherExe).FileVersion
        $expectedVersion = [version]::new($parsedVersion.Major, $parsedVersion.Minor, $parsedVersion.Build, [Math]::Max(0, $parsedVersion.Revision))
        if ($actualVersion -ne $expectedVersion) { throw "Published EXE version $actualVersion does not match $ReleaseVersion." }
    }
    Copy-Item -LiteralPath $launcherExe -Destination $releaseStage -Force
    $launcherHash = (Get-FileHash -LiteralPath $launcherExe -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText((Join-Path $releaseStage 'SCPSL-ModLaunch.exe.sha256'), "$launcherHash  SCPSL-ModLaunch.exe`n", [Text.UTF8Encoding]::new($false))
    foreach ($name in @('README.md', 'LICENSE', 'THIRD_PARTY_NOTICES.md')) {
        Copy-Item -LiteralPath (Join-Path $projectRoot $name) -Destination $releaseStage -Force
    }
    $releaseNotices = Join-Path $releaseStage 'third-party-licenses'
    New-Item -ItemType Directory -Path $releaseNotices -Force | Out-Null
    Get-ChildItem -LiteralPath (Join-Path $projectRoot 'third-party-licenses') -File | Copy-Item -Destination $releaseNotices -Force
    Copy-Item -LiteralPath (Join-Path $projectRoot 'vendor/MelonLoader/PROVENANCE.md') -Destination (Join-Path $releaseNotices 'MelonLoader-PROVENANCE.md') -Force

    # Use the verified package's notices so dependency updates cannot retain stale vendor copies.
    Copy-Item -LiteralPath (Join-Path $modPatchStage 'licenses') -Destination (Join-Path $releaseNotices 'ModPatch') -Recurse
    Copy-Item -LiteralPath (Join-Path $projectRoot 'vendor/ModPatch/PROVENANCE.md') -Destination (Join-Path $releaseNotices 'ModPatch-PROVENANCE.md') -Force
    $docsPath = Join-Path $projectRoot 'docs'
    if (Test-Path -LiteralPath $docsPath -PathType Container) {
        $releaseDocs = Join-Path $releaseStage 'docs'
        New-Item -ItemType Directory -Path $releaseDocs -Force | Out-Null
        Get-ChildItem -LiteralPath $docsPath -Filter '*.md' -File | Copy-Item -Destination $releaseDocs -Force
    }
    # The full download includes documentation and notices; updates use the separate EXE.
    $distributionName = 'SCPSL-ModLaunch-win-x64.zip'
    $distribution = Join-Path $stageRoot $distributionName
    [IO.Compression.ZipFile]::CreateFromDirectory($releaseStage, $distribution, [IO.Compression.CompressionLevel]::Optimal, $false)
    Copy-Item -LiteralPath $distribution -Destination $releaseStage
    $distributionHash = (Get-FileHash -LiteralPath $distribution -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText((Join-Path $releaseStage ($distributionName + '.sha256')), "$distributionHash  $distributionName`n", [Text.UTF8Encoding]::new($false))
    # Remove standalone companion and source files left by older packaging runs.
    Get-ChildItem -LiteralPath $releaseRoot -File | Where-Object {
        $_.Name -like 'SCPSL-ModPatch.Cli-*.zip*' -or
        $_.Name -in @('SCPSL-ModLaunch.ModPatch.Headless-win-x64.zip', 'SCPSL-ModLaunch.ModPatch.Headless-win-x64.zip.sha256') -or
        $_.Name -like 'SCPSL.ModPatch.sources.*.zip' -or
        $_.Name -like 'SCPSL.ModPatch.sources.*.zip.sha256'
    } | Remove-Item -Force
    $staleNoticeFiles = @{
        'native-bootstrap-pr13' = @('README.md', 'provenance.json', 'LICENSE-MelonLoader.md', 'NOTICE-MelonLoader.txt', 'LICENSE-Dobby.txt')
        'Il2CppInterop' = @('Il2CppInterop.Generator.455c42a-source.zip', 'Il2CppInterop.Generator.455c42a-source.zip.sha256',
            'Il2CppInterop.Generator.dll.sha256', 'LICENSE-GPL-3.0.txt', 'LICENSE-LGPL-3.0.txt', 'PROVENANCE.md')
    }
    $releaseNoticeRoot = Join-Path $releaseRoot 'third-party-licenses'
    foreach ($entry in $staleNoticeFiles.GetEnumerator()) {
        $noticePath = Join-Path $releaseNoticeRoot $entry.Key
        if (-not (Test-Path -LiteralPath $noticePath -PathType Container)) { continue }
        foreach ($directory in Get-Item -LiteralPath $artifactRoot, $releaseRoot, $releaseNoticeRoot, $noticePath -Force) {
            if ($directory.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
                throw "The release notice path '$noticePath' contains a link."
            }
        }
        Get-ChildItem -LiteralPath $noticePath -File | Where-Object { $_.Name -in $entry.Value } |
            ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force }
        if (-not (Get-ChildItem -LiteralPath $noticePath -Force)) {
            [IO.Directory]::Delete($noticePath)
        }
    }
    Get-ChildItem -LiteralPath $releaseStage | Copy-Item -Destination $releaseRoot -Recurse -Force
    Write-Host "Release artifacts: $releaseRoot"
}
finally { Pop-Location }
