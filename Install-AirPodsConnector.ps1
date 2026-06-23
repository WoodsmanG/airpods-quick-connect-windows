[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$sourceScript = Join-Path $PSScriptRoot 'Connect-AirPods.ps1'
$installDir = Join-Path $env:LOCALAPPDATA 'AirPodsConnector'
$installedScript = Join-Path $installDir 'Connect-AirPods.ps1'
$launcherProject = Join-Path $PSScriptRoot 'Launcher\AirPodsLauncher.csproj'
$launcherPublishDir = Join-Path $PSScriptRoot 'Launcher\bin\Release\net6.0-windows\publish'
$installedLauncher = Join-Path $installDir 'AirPodsLauncher.exe'
$shortcutPath = Join-Path ([Environment]::GetFolderPath('Desktop')) '连接 AirPods.lnk'

New-Item -ItemType Directory -Path $installDir -Force | Out-Null
Copy-Item -LiteralPath $sourceScript -Destination $installedScript -Force

& dotnet publish $launcherProject -c Release --self-contained false --nologo | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'AirPods 启动器编译失败。' }
Copy-Item -Path (Join-Path $launcherPublishDir '*') -Destination $installDir -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'OPEN_SOURCE_NOTICES.md') -Destination $installDir -Force

$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($shortcutPath)
$shortcut.TargetPath = $installedLauncher
$shortcut.Arguments = ''
$shortcut.WorkingDirectory = $installDir
$shortcut.Description = '一键连接并切换到 AirPods'
$shortcut.IconLocation = "$env:SystemRoot\System32\DevicePairingWizard.exe,0"
$shortcut.WindowStyle = 7
$shortcut.Save()

[pscustomobject]@{
    InstalledScript = $installedScript
    InstalledLauncher = $installedLauncher
    Shortcut = $shortcutPath
}
