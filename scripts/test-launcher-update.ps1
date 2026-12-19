[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$LauncherPath,
    [Parameter(Mandatory)][string]$UpdatedLauncherPath
)

# Native Windows qualification using disposable synthetic game directories only.
# Build the second EXE with package.ps1 -ReleaseVersion and retain it outside artifacts/release.
$ErrorActionPreference = 'Stop'
if (-not [OperatingSystem]::IsWindows()) { throw 'This packaged-launcher check requires Windows.' }
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$launcher = (Resolve-Path -LiteralPath $LauncherPath).Path
$updated = (Resolve-Path -LiteralPath $UpdatedLauncherPath).Path
$originalVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($launcher).FileVersion
$updatedVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($updated).FileVersion
if ([version]$updatedVersion -le [version]$originalVersion) { throw 'The test update must have a newer embedded version.' }
$updatedHash = (Get-FileHash -LiteralPath $updated -Algorithm SHA256).Hash
$evidence = Join-Path $projectRoot ('artifacts/qualification/UPD-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N').Substring(0, 6))
New-Item -ItemType Directory -Path $evidence | Out-Null

function Assert-Check([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

function New-Fixture([string]$Name) {
    $root = Join-Path $evidence $Name
    $private = Join-Path $root '.modlaunch'
    New-Item -ItemType Directory -Path $private | Out-Null
    $exe = Join-Path $root 'SCPSL-ModLaunch.exe'
    Copy-Item -LiteralPath $launcher -Destination $exe
    # A framework-dependent developer build also needs its adjacent managed files.
    $buildDir = Split-Path $launcher
    foreach ($name in @('SCPSL-ModLaunch.dll', 'SCPSL-ModLaunch.deps.json', 'SCPSL-ModLaunch.runtimeconfig.json',
            'SCPSL.ModLaunch.Core.dll', 'SCPSL-ModLaunch.ModPatch.Headless.dll', 'Tomlet.dll')) {
        $path = Join-Path $buildDir $name
        if (Test-Path -LiteralPath $path) { Copy-Item -LiteralPath $path -Destination $root }
    }
    # Backup inspects the PE resource directory. Use an unstamped Windows image for this fixture.
    Copy-Item -LiteralPath $launcher -Destination (Join-Path $root 'GameAssembly.dll')
    foreach ($relative in @('SCPSL.exe', 'SCPSL_Data/globalgamemanagers', 'SCPSL_Data/il2cpp_data/Metadata/global-metadata.dat')) {
        $path = Join-Path $root $relative
        [IO.Directory]::CreateDirectory((Split-Path $path)) | Out-Null
        [IO.File]::WriteAllText($path, "original fixture $relative")
    }
    return @{ Root = $root; Exe = $exe; Private = $private }
}

function Stage-Update($Fixture) {
    $directory = Join-Path $Fixture.Private 'updates'
    New-Item -ItemType Directory -Path $directory -Force | Out-Null
    Copy-Item -LiteralPath $updated -Destination (Join-Path $directory "launcher-$updatedHash.bin")
    @{ schemaVersion = 1; version = $updatedVersion; sha256 = $updatedHash } |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $directory 'pending.json') -Encoding utf8NoBOM
}

function Invoke-Launcher($Fixture, [string[]]$LaunchArgs, [string]$Name) {
    $start = [Diagnostics.ProcessStartInfo]::new($Fixture.Exe)
    $start.WorkingDirectory = $Fixture.Root
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.Environment['MODLAUNCH_NO_DIALOG'] = '1'
    foreach ($argument in $LaunchArgs) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit(50000)) {
            $process.Kill($true)
            $process.WaitForExit()
            throw 'Synthetic launcher invocation timed out.'
        }
        $output = $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()
        [IO.File]::WriteAllText((Join-Path $Fixture.Root "$Name.log"), $output)
        return @{ ExitCode = $process.ExitCode; Output = $output }
    }
    finally { $process.Dispose() }
}

# A staged update must remain pending for every action which exits before a game does.
$fixture = New-Fixture 'game'
Stage-Update $fixture
$originalHash = (Get-FileHash -LiteralPath $launcher).Hash
function Assert-Deferred($result, [int]$expectedExit) {
    Assert-Check ($result.ExitCode -eq $expectedExit) "Unexpected launcher exit $($result.ExitCode): $($result.Output)"
    Assert-Check ($result.Output -notmatch 'Checking for a newer SCPSL-ModLaunch release|Installed SCPSL-ModLaunch') 'Unexpected launcher update attempt.'
    Assert-Check ((Get-FileHash -LiteralPath $fixture.Exe).Hash -eq $originalHash) 'Root launcher changed.'
    Assert-Check (Test-Path -LiteralPath (Join-Path $fixture.Private 'updates/pending.json')) 'Pending update was consumed.'
    Assert-Check (-not (Test-Path -LiteralPath (Join-Path $fixture.Private 'SCPSL-ModLaunch.exe'))) 'Launcher was relocated.'
    Assert-Check (@(Get-ChildItem -LiteralPath $fixture.Root -Filter '*.lnk').Count -eq 0) 'A shortcut was created.'
}

Assert-Deferred (Invoke-Launcher $fixture @('--modlaunch-backup') 'backup') 0
Assert-Deferred (Invoke-Launcher $fixture @('--modlaunch-restore') 'restore') 0
Assert-Deferred (Invoke-Launcher $fixture @('--modlaunch-recover-only') 'recover') 1
$gameFile = Join-Path $fixture.Root 'GameAssembly.dll'
[IO.File]::WriteAllText($gameFile, 'external edit')
$result = Invoke-Launcher $fixture @('--modlaunch-restore') 'unattended-conflict'
Assert-Deferred $result 1
Assert-Check ($result.Output.Contains('GameAssembly.dll')) 'Restore did not identify the conflict.'
Assert-Check ((Get-Content -LiteralPath $gameFile -Raw) -eq 'external edit') 'Restore overwrote an unconfirmed change.'
[IO.File]::WriteAllText((Join-Path $fixture.Private 'settings.json'), 'invalid settings JSON')
Assert-Deferred (Invoke-Launcher $fixture @('--modlaunch-cli') 'failed-preparation') 1
Write-Output "Launcher backup, unattended restore, and deferred-update checks passed. Evidence: $evidence"
