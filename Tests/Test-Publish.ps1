#requires -Version 7.4
# Local folder builds only. No installer creation, signing, upload or Git operations.
[CmdletBinding()]
param(
    [ValidateSet('win-x64', 'linux-x64')]
    [string[]] $RuntimeIdentifier = @('win-x64', 'linux-x64'),
    [switch] $IncludeCharacterThemes,
    [switch] $SmokeTest,
    [string] $SampleVideo
)

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$localRid = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
if ($SmokeTest -and $localRid -notin $RuntimeIdentifier) { throw "Smoke tests require the local target $localRid" }
if ($SampleVideo) {
    if (!$SmokeTest) { throw 'Use -SampleVideo with -SmokeTest' }
    $SampleVideo = (Get-Item -LiteralPath $SampleVideo).FullName
}
$work = [IO.Directory]::CreateTempSubdirectory('playroom-preflight-').FullName
Write-Output "Local checks in $work"

function Test-NativeArchitecture([string] $File, [bool] $Windows) {
    $stream = [IO.BinaryReader]::new([IO.File]::OpenRead($File))
    try {
        if ($Windows) {
            if ($stream.ReadUInt16() -ne 0x5a4d) { throw "Missing MZ header in $File" }
            $stream.BaseStream.Position = 60
            $stream.BaseStream.Position = $stream.ReadUInt32()
            if ($stream.ReadUInt32() -ne 0x4550 -or $stream.ReadUInt16() -ne 0x8664) {
                throw "Expected Windows x64 in $File"
            }
        } else {
            if ($stream.ReadUInt32() -ne 0x464c457f -or $stream.ReadByte() -ne 2) { throw "Expected ELF64 in $File" }
            $stream.BaseStream.Position = 18
            if ($stream.ReadUInt16() -ne 62) { throw "Expected Linux x64 in $File" }
        }
    } finally { $stream.Dispose() }
}

function Test-VlcFiles([string] $Folder, $Expected) {
    $assets = Get-Content -Raw -LiteralPath (Join-Path $project 'obj/project.assets.json') | ConvertFrom-Json -AsHashtable
    $package = $assets.libraries.Keys | Where-Object { $_ -like 'VideoLAN.LibVLC.Windows/*' }
    if (!$package) { throw 'Windows VLC dependency missing from restore' }
    $source = $assets.packageFolders.Keys | ForEach-Object {
        Join-Path $_ $assets.libraries[$package].path 'build/x64'
    } | Where-Object { Test-Path -LiteralPath $_ -PathType Container } | Select-Object -First 1
    if (!$source) { throw 'Missing restored VLC package' }
    foreach ($file in Get-ChildItem -LiteralPath $source -Recurse -File) {
        $path = [IO.Path]::GetRelativePath($source, $file.FullName).Replace('\', '/')
        if ($path -notmatch '^(libvlc(core)?\.dll$|(plugins|hrtfs|lua)/)') { continue }
        $relative = "libvlc/win-x64/$path"
        [void]$Expected.Add($relative)
        $target = Join-Path $Folder $relative
        if ((Get-FileHash -LiteralPath $file.FullName).Hash -ne (Get-FileHash -LiteralPath $target).Hash) {
            throw "LibVLC file differs from restored package: $relative"
        }
    }
}

function Test-LocalPlayback([string] $Folder) {
    # Keep both the original output and the test runner build separate from the copy under test.
    $runner = Join-Path $work 'runner'
    $copy = Join-Path $work 'playroom smoke'
    $art = $IncludeCharacterThemes.IsPresent
    dotnet publish (Join-Path $PSScriptRoot 'Playroom.Integration.csproj') -c Release -r $localRid `
        --self-contained true -o $runner "-p:IncludeCharacterThemes=$art" --disable-build-servers -warnaserror -v:q
    if ($LASTEXITCODE) { throw 'Test runner build failed' }
    New-Item -Path $copy -ItemType Directory | Out-Null
    Get-ChildItem -LiteralPath $Folder -Force | Where-Object { $_.Name -ne 'datachannel.dll' } |
        Copy-Item -Destination $copy -Recurse
    $start = if ($IsWindows) { 'Playroom.Integration.exe' } else { 'Playroom.Integration' }
    foreach ($name in @($start, 'Playroom.Integration.dll', 'Playroom.Integration.deps.json',
                      'Playroom.Integration.runtimeconfig.json', 'Avalonia.Headless.dll')) {
        Copy-Item -LiteralPath (Join-Path $runner $name) -Destination $copy
    }

    $exe = Join-Path $copy $start
    $previewArgs = @('--preview', (Join-Path $work 'previews'))
    if ($SampleVideo) { $previewArgs += $SampleVideo }
    Push-Location -LiteralPath $copy
    try {
        # Linux can resolve a system installation even if we omit the bundled library.
        if ($IsWindows) {
            & $exe --missing-webrtc
            if ($LASTEXITCODE) { throw 'Missing WebRTC runtime check failed' }
            Copy-Item -LiteralPath (Join-Path $Folder 'datachannel.dll') -Destination $copy
        }
        & $exe @previewArgs
        if ($LASTEXITCODE) { throw "$localRid render check failed" }
        & $exe --smoke
        if ($LASTEXITCODE) { throw "$localRid playback check failed" }
    } finally { Pop-Location }
    Write-Output "PASS $localRid rendering, native media, WebRTC initialization and two-process playback"
}

foreach ($rid in $RuntimeIdentifier) {
    $folder = Join-Path $work $rid
    $windows = $rid -eq 'win-x64'
    $art = $IncludeCharacterThemes.IsPresent
    dotnet publish (Join-Path $project 'playroom.csproj') -c Release -r $rid --self-contained true -o $folder `
        "-p:IncludeCharacterThemes=$art" --disable-build-servers -warnaserror -v:q
    if ($LASTEXITCODE) { throw "$rid publish failed" }

    $launcher = if ($windows) { 'playroom.exe' } else { 'playroom' }
    $config = Get-Content -Raw -LiteralPath (Join-Path $folder 'playroom.runtimeconfig.json') | ConvertFrom-Json -AsHashtable
    $deps = Get-Content -Raw -LiteralPath (Join-Path $folder 'playroom.deps.json') | ConvertFrom-Json -AsHashtable
    $target = $deps.runtimeTarget.name
    if (!$target.EndsWith("/$rid") -or 'Microsoft.NETCore.App' -notin $config.runtimeOptions.includedFrameworks.name) {
        throw "$rid did not produce the expected self-contained application"
    }

    $expected = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($name in @($launcher, 'playroom.deps.json', 'playroom.runtimeconfig.json')) { [void]$expected.Add($name) }
    foreach ($package in $deps.targets[$target].Values) {
        foreach ($type in @('runtime', 'native', 'resources')) {
            foreach ($path in $package[$type].Keys) {
                if ($path -match '\.(pdb|lib)$') { continue }
                [void]$expected.Add([IO.Path]::GetFileName($path))
            }
        }
    }

    if ($windows) {
        Test-VlcFiles $folder $expected
        $native = 'coreclr.dll','datachannel.dll','libcrypto-3-x64.dll','libssl-3-x64.dll','libSkiaSharp.dll','libHarfBuzzSharp.dll',
            'libvlc/win-x64/libvlc.dll','libvlc/win-x64/plugins/codec/libavcodec_plugin.dll'
    } else {
        $native = 'libcoreclr.so','datachannel.so','libSkiaSharp.so','libHarfBuzzSharp.so'
        if ($IsLinux -and !([IO.File]::GetUnixFileMode((Join-Path $folder $launcher)) -band [IO.UnixFileMode]::UserExecute)) {
            throw 'Linux app host is not executable'
        }
    }
    foreach ($name in @($launcher) + $native) { Test-NativeArchitecture (Join-Path $folder $name) $windows }

    $files = Get-ChildItem -LiteralPath $folder -Recurse -File -Force
    foreach ($file in $files) {
        $path = [IO.Path]::GetRelativePath($folder, $file.FullName).Replace('\', '/')
        if (!$expected.Remove($path) -or $path -match 'Avalonia\.Headless|DiagnosticsSupport|Playroom\.Integration') {
            throw "Unexpected file in $rid output: $path"
        }
    }
    if ($expected.Count) { throw "Missing files in $rid output: $($expected -join ', ')" }

    $bytes = [IO.File]::ReadAllBytes((Join-Path $folder 'playroom.dll'))
    $assembly = [Text.Encoding]::UTF8.GetString($bytes)
    foreach ($path in @($project, $HOME)) {
        if ($path.Length -le 3) { continue }
        foreach ($form in @($path, $path.Replace('\','/')) | Sort-Object -Unique -CaseSensitive) {
            # PDB records use UTF-8. Managed string literals use UTF-16LE.
            $wide = [Text.Encoding]::UTF8.GetString([Text.Encoding]::Unicode.GetBytes($form))
            if ($assembly.Contains($form, [StringComparison]::OrdinalIgnoreCase) -or
                $assembly.Contains($wide, [StringComparison]::OrdinalIgnoreCase)) {
                throw "Local build path in $rid assembly"
            }
        }
    }
    $sheets = [regex]::Matches($assembly, 'ListeningClub\w*[123]\.png').Value | Sort-Object -Unique
    if (($art -and $sheets.Count -ne 12) -or (!$art -and $sheets.Count)) { throw "Unexpected artwork in $rid" }
    $size = [math]::Round(($files | Measure-Object Length -Sum).Sum / 1MB, 1)
    Write-Output "PASS $rid  $($files.Count) files  $size MiB  $($sheets.Count) portrait sheets"
}

if ($SmokeTest) { Test-LocalPlayback (Join-Path $work $localRid) }
