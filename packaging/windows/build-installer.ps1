#requires -Version 7.4
# Stages the self-contained win-x64 build with Visual C++ CRT DLLs and builds the Inno Setup installer.
[CmdletBinding()]
param(
    [string] $PublishDir,
    [string] $Version,
    [string] $OutputDir,
    [string] $IsccPath
)

$ErrorActionPreference = 'Stop'

if (!$IsWindows) {
    throw 'Building the Windows Inno Setup installer requires Windows.'
}

$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$csprojPath = Join-Path $repoRoot 'playroom.csproj'
$issPath = Join-Path $PSScriptRoot 'playroom.iss'

function Get-ProjectVersion([string] $ProjectFile) {
    [xml]$xml = Get-Content -Raw -LiteralPath $ProjectFile
    $ver = ($xml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
    if ([string]::IsNullOrWhiteSpace($ver)) {
        throw "Could not read <Version> from $ProjectFile"
    }
    return $ver.Trim()
}

function Get-NumericVersion([string] $RawVersion) {
    if ($RawVersion -notmatch '^(\d+)\.(\d+)\.(\d+)(?:\.(\d+))?') {
        throw "Version '$RawVersion' must start with Major.Minor.Patch (e.g. 1.0.0)"
    }
    $rev = if ($Matches[4]) { $Matches[4] } else { '0' }
    return "$($Matches[1]).$($Matches[2]).$($Matches[3]).$rev"
}

function Find-VcCrtDir {
    $candidates = [Collections.Generic.List[string]]::new()

    if ($env:VCToolsRedistDir -and (Test-Path -LiteralPath $env:VCToolsRedistDir -PathType Container)) {
        Get-ChildItem -Path (Join-Path $env:VCToolsRedistDir 'x64') -Directory -Filter 'Microsoft.VC*.CRT' -ErrorAction SilentlyContinue |
            Sort-Object FullName |
            ForEach-Object { $candidates.Add($_.FullName) }
    }

    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path -LiteralPath $vswhere -PathType Leaf) {
        $vsPaths = & $vswhere -products * -property installationPath
        foreach ($vs in @($vsPaths)) {
            if ([string]::IsNullOrWhiteSpace($vs)) { continue }
            $msvcRoot = Join-Path $vs 'VC\Redist\MSVC'
            if (!(Test-Path -LiteralPath $msvcRoot -PathType Container)) { continue }
            Get-ChildItem -Path $msvcRoot -Directory -ErrorAction SilentlyContinue |
                Sort-Object Name |
                ForEach-Object {
                    Get-ChildItem -Path (Join-Path $_.FullName 'x64') -Directory -Filter 'Microsoft.VC*.CRT' -ErrorAction SilentlyContinue |
                        Sort-Object FullName |
                        ForEach-Object { $candidates.Add($_.FullName) }
                }
        }
    }

    $selected = $candidates | Select-Object -Last 1
    if (!$selected) {
        throw 'Visual C++ v14 x64 CRT redistributable directory not found. Install Visual Studio Build Tools with C++ redistributables or set VCToolsRedistDir.'
    }
    return $selected
}

function Find-Iscc([string] $ExplicitPath) {
    if ($ExplicitPath) {
        if (!(Test-Path -LiteralPath $ExplicitPath -PathType Leaf)) {
            throw "ISCC.exe not found at '$ExplicitPath'"
        }
        return (Resolve-Path -LiteralPath $ExplicitPath).Path
    }

    $cmd = Get-Command 'ISCC.exe' -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    $candidates = @(
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe')
    ) | Where-Object { $_ -and (Test-Path -LiteralPath $_ -PathType Leaf) }

    $found = $candidates | Select-Object -First 1
    if (!$found) {
        throw 'Inno Setup 6 compiler (ISCC.exe) not found. Install Inno Setup 6 or pass -IsccPath.'
    }
    return $found
}

function Assert-PeX64([string] $FilePath) {
    $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($FilePath))
    try {
        if ($reader.ReadUInt16() -ne 0x5a4d) { throw "Missing MZ header in $FilePath" }
        $reader.BaseStream.Position = 60
        $reader.BaseStream.Position = $reader.ReadUInt32()
        if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne 0x8664) {
            throw "Expected Windows x64 binary: $FilePath"
        }
    } finally {
        $reader.Dispose()
    }
}

if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = Get-ProjectVersion $csprojPath
} else {
    $Version = $Version.Trim().TrimStart('v', 'V')
}
$numericVersion = Get-NumericVersion $Version

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $repoRoot 'dist\windows'
}
New-Item -Path $OutputDir -ItemType Directory -Force | Out-Null
$OutputDir = (Resolve-Path -LiteralPath $OutputDir).Path

$stageDir = Join-Path $OutputDir 'staged-win-x64'
if (Test-Path -LiteralPath $stageDir) {
    Remove-Item -LiteralPath $stageDir -Recurse -Force
}

if ([string]::IsNullOrWhiteSpace($PublishDir)) {
    Write-Output "Publishing playroom (win-x64, Release, self-contained) into $stageDir..."
    dotnet publish $csprojPath -c Release -r win-x64 --self-contained true -o $stageDir `
        --disable-build-servers -warnaserror -v:q
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }
} else {
    $PublishDir = (Resolve-Path -LiteralPath $PublishDir).Path
    Write-Output "Staging published win-x64 output from $PublishDir..."
    New-Item -Path $stageDir -ItemType Directory -Force | Out-Null
    Copy-Item -Path (Join-Path $PublishDir '*') -Destination $stageDir -Recurse -Force
}

foreach ($required in @('playroom.exe', 'datachannel.dll', 'libvlc\win-x64\libvlc.dll')) {
    $full = Join-Path $stageDir $required
    if (!(Test-Path -LiteralPath $full -PathType Leaf)) {
        throw "Required published file missing from staging directory: $required"
    }
}

# Bundle the Visual C++ v14 x64 runtime DLLs required by datachannel.dll for internet rooms.
$crtDir = Find-VcCrtDir
Write-Output "Bundling Visual C++ x64 CRT DLLs from $crtDir..."
foreach ($dll in @('msvcp140.dll', 'vcruntime140.dll', 'vcruntime140_1.dll')) {
    $src = Join-Path $crtDir $dll
    if (!(Test-Path -LiteralPath $src -PathType Leaf)) {
        throw "Missing required CRT library: $src"
    }
    Assert-PeX64 $src
    Copy-Item -LiteralPath $src -Destination $stageDir -Force
}

$iscc = Find-Iscc $IsccPath
$outputBase = "playroom-setup-$Version-win-x64"
Write-Output "Compiling Inno Setup installer ($outputBase.exe) with $iscc..."

& $iscc `
    "/DAppVersion=$Version" `
    "/DAppNumericVersion=$numericVersion" `
    "/DPublishDir=$stageDir" `
    "/DOutputDir=$OutputDir" `
    "/DOutputBaseFilename=$outputBase" `
    $issPath

if ($LASTEXITCODE -ne 0) {
    throw "ISCC.exe failed with exit code $LASTEXITCODE"
}

$installerPath = Join-Path $OutputDir "$outputBase.exe"
if (!(Test-Path -LiteralPath $installerPath -PathType Leaf)) {
    throw "Expected installer was not produced: $installerPath"
}

$hash = (Get-FileHash -LiteralPath $installerPath -Algorithm SHA256).Hash.ToLowerInvariant()
$shaPath = "$installerPath.sha256"
[IO.File]::WriteAllText($shaPath, "$hash  $outputBase.exe`n", [Text.Encoding]::ASCII)

$sizeMb = [math]::Round((Get-Item -LiteralPath $installerPath).Length / 1MB, 2)
Write-Output "Built installer: $installerPath ($sizeMb MiB)"
Write-Output "SHA-256: $hash"
