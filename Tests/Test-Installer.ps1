#requires -Version 7.4
# Installs, updates and uninstalls the Windows installer silently for the current user.
[CmdletBinding()]
param([Parameter(Mandatory)] [string] $Installer)

$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'The installer only runs on Windows' }
$Installer = (Get-Item -LiteralPath $Installer).FullName
$uninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{0378606A-71BD-46AE-8434-68D2FC76E1EF}_is1'
foreach ($hive in 'HKCU:', 'HKLM:') {
    if (Test-Path -LiteralPath "$hive\$uninstallKey") { throw 'playroom is already installed here. This test would replace and remove it.' }
}

$work = [IO.Directory]::CreateTempSubdirectory('playroom-installer-').FullName
$folder = Join-Path $work 'playroom test'
$exe = Join-Path $folder 'playroom.exe'
$data = Join-Path $env:LOCALAPPDATA 'playroom'
$marker = Join-Path $data 'installer-test.txt'
$app = $null
Write-Output "Installer checks in $work"

function Invoke-Silent([string] $File, [string] $Step, [string[]] $Options) {
    $log = Join-Path $work "$Step.log"
    $process = Start-Process $File -PassThru -ArgumentList (
        @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/LOG=`"$log`"") + $Options)
    if (!$process.WaitForExit(180000)) {
        $process.Kill($true)
        Get-Content -LiteralPath $log -Tail 40 | Out-Host
        throw "$Step did not finish"
    }
    if ($process.ExitCode) {
        Get-Content -LiteralPath $log -Tail 40 | Out-Host
        throw "$Step failed with exit code $($process.ExitCode)"
    }
}

function Get-InstalledApp { Get-Process playroom -ErrorAction SilentlyContinue | Where-Object Path -eq $exe | Select-Object -First 1 }

try {
    Invoke-Silent $Installer 'install' @('/CURRENTUSER', "/DIR=`"$folder`"")
    foreach ($name in 'playroom.exe', 'datachannel.dll', 'msvcp140.dll', 'vcruntime140.dll', 'vcruntime140_1.dll',
                      'libvlc/win-x64/libvlc.dll', 'LICENSE', 'THIRD_PARTY_NOTICES.md') {
        if (!(Test-Path -LiteralPath (Join-Path $folder $name) -PathType Leaf)) { throw "Missing installed file: $name" }
    }
    $shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'playroom.lnk'
    if (!(Test-Path -LiteralPath $shortcut)) { throw 'Missing Start menu shortcut' }
    $version = (Get-Item -LiteralPath $exe).VersionInfo.ProductVersion.Split('+')[0]
    $registered = (Get-ItemProperty -LiteralPath "HKCU:\$uninstallKey").DisplayVersion
    if ($registered -ne $version) { throw "Installed $version but registered $registered" }

    # update over a running app. without /DIR it has to find the existing install by itself
    New-Item -Path $data -ItemType Directory -Force | Out-Null
    Set-Content -LiteralPath $marker -Value 'keep'
    $stale = Join-Path $folder 'libvlc/win-x64/plugins/stale_plugin.dll'
    Set-Content -LiteralPath $stale -Value 'old'
    Remove-Item -LiteralPath (Join-Path $folder 'LICENSE')
    if (Get-InstalledApp) { throw 'A silent install opened the app' }
    $app = Start-Process $exe -PassThru
    if ($app.WaitForExit(8000)) { throw "The installed app exited with code $($app.ExitCode)" }
    Invoke-Silent $Installer 'update' @('/CURRENTUSER', '/relaunch=1')
    if (!$app.WaitForExit(5000)) { throw 'The update left the old app running' }
    # the app updates itself with these options and expects to be opened again
    for ($i = 0; !($app = Get-InstalledApp) -and $i -lt 40; $i++) { Start-Sleep -Milliseconds 250 }
    if (!$app) { throw 'The update did not open the new app' }
    $app.Kill()
    $app.WaitForExit()
    if (!(Test-Path -LiteralPath (Join-Path $folder 'LICENSE'))) { throw 'The update did not reuse the install folder' }
    if (Test-Path -LiteralPath $stale) { throw 'The update kept an old VLC plugin' }
    if (!(Test-Path -LiteralPath $marker)) { throw 'The update removed user data' }

    Invoke-Silent (Join-Path $folder 'unins000.exe') 'uninstall'
    # the uninstaller finishes from a temporary copy of itself
    for ($i = 0; (Test-Path -LiteralPath $folder) -and $i -lt 80; $i++) { Start-Sleep -Milliseconds 250 }
    if (Test-Path -LiteralPath $folder) { throw 'Uninstalling left files behind' }
    if (Test-Path -LiteralPath $shortcut) { throw 'Uninstalling left the Start menu shortcut' }
    if (!(Test-Path -LiteralPath $marker)) { throw 'Uninstalling removed user data' }
} finally {
    if ($app -and !$app.HasExited) { $app.Kill() }
    Remove-Item -LiteralPath $marker -ErrorAction SilentlyContinue
}
Write-Output "PASS installer ${version}: silent install, update over a running app and uninstall"
