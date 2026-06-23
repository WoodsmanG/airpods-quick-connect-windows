$launcher = Join-Path $env:LOCALAPPDATA 'AirPodsConnector\AirPodsLauncher.exe'
if (Test-Path -LiteralPath $launcher) {
    Start-Process -FilePath $launcher -WindowStyle Hidden
}
