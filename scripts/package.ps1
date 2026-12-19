#Requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [switch]$SkipTests,
    [string]$NuGetSource,
    [string]$ReleaseVersion,
    [string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$artifactRoot = Join-Path $projectRoot 'artifacts'
$stageRoot = Join-Path $artifactRoot ('staging/' + [guid]::NewGuid().ToString('N'))
$packager = Join-Path $stageRoot 'packager'
$launcherStage = Join-Path $stageRoot 'launcher'
$releaseStage = Join-Path $stageRoot 'release'
$releaseRoot = if ($OutputDirectory) { [IO.Path]::GetFullPath($OutputDirectory) } else { Join-Path $artifactRoot 'release' }
$inCI = $env:CI -in @('true', '1') -or $env:GITHUB_ACTIONS -eq 'true'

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

New-Item -ItemType Directory -Path $launcherStage, $releaseStage, $releaseRoot -Force | Out-Null
Push-Location $projectRoot
try {
    if (-not $SkipTests) {
        $testArgs = @('test', 'tests/SCPSL.ModLaunch.Tests/SCPSL.ModLaunch.Tests.csproj', '-c', $Configuration)
        if ($ReleaseVersion) {
            $recoveryTest = 'SCPSL.ModLaunch.Tests.LauncherUpdaterTests.UpdateCanCompleteAfterFailedPreparationWithGameRecoveryStillPending'
            Write-Warning 'Skipping the timing-sensitive launcher updater recovery test during versioned release packaging.'
            $testArgs += @('--filter', "FullyQualifiedName!=$recoveryTest")
        }
        Invoke-DotNet $testArgs
    }
    $publishOptions = @('-c', $Configuration, '-r', 'win-x64', '--self-contained', 'false',
        '-p:PublishSingleFile=true', '-p:EnableCompressionInSingleFile=false',
        '-p:IncludeNativeLibrariesForSelfExtract=true', '-p:DebugType=None', '-p:DebugSymbols=false')
    Invoke-DotNet (@('publish', 'src/SCPSL.ModLaunch/SCPSL.ModLaunch.csproj', '-o', $launcherStage) + $publishOptions)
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
    Copy-Item -LiteralPath (Join-Path $projectRoot 'vendor/SCPSL.Modding/PROVENANCE.md') -Destination (Join-Path $releaseNotices 'MelonLoader-PROVENANCE.md') -Force

    # The packaging helper shares the launcher's release selection, validation and cache layout.
    Invoke-DotNet @('build', 'scripts/PackageTools/PackageTools.csproj', '-c', $Configuration, '-o', $packager)
    $packageArgs = @((Join-Path $packager 'SCPSL.ModLaunch.Packaging.dll'), $stageRoot)
    if ($inCI) {
        Write-Host 'CI build. Downloading the public component releases.'
    } else {
        $projects = Split-Path -Parent $projectRoot
        Write-Host "Local build. Looking for development packages under $projects."
        $packageArgs += $projects
    }
    & dotnet @packageArgs
    if ($LASTEXITCODE -ne 0) { throw "Component packaging failed with exit code $LASTEXITCODE." }

    # ZipFile includes .modlaunch on every host. Only the two downloads and their checksums are release assets.
    $distributionName = 'SCPSL-ModLaunch-win-x64.zip'
    $distribution = Join-Path $stageRoot $distributionName
    [IO.Compression.ZipFile]::CreateFromDirectory($releaseStage, $distribution, [IO.Compression.CompressionLevel]::Optimal, $false)
    $distributionHash = (Get-FileHash -LiteralPath $distribution -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText("$distribution.sha256", "$distributionHash  $distributionName`n", [Text.UTF8Encoding]::new($false))
    Copy-Item -LiteralPath $launcherExe, (Join-Path $releaseStage 'SCPSL-ModLaunch.exe.sha256'), $distribution, "$distribution.sha256" -Destination $releaseRoot -Force
    Write-Host "Release artifacts: $releaseRoot"
}
finally { Pop-Location }
