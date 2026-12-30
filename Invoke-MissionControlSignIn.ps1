[CmdletBinding()]
param([switch]$LaunchDesktop,[switch]$MountDrives,[switch]$Minimized)
$ErrorActionPreference = "Stop"
if ($LaunchDesktop) {
    $showWindow = Get-ItemPropertyValue -LiteralPath 'HKCU:\Software\RcloneMissionControl' -Name ShowWindowAtSignIn -ErrorAction SilentlyContinue
    $launch = @{
        FilePath = Join-Path $PSScriptRoot "MissionControl.Desktop.exe"
        WorkingDirectory = $PSScriptRoot
    }
    if ($showWindow -ne 1 -or $Minimized) {
        $launch.ArgumentList = '--api-check'
        $launch.WindowStyle = 'Hidden'
    }
    Start-Process @launch -ErrorAction Continue
}
if ($MountDrives) { & (Join-Path $PSScriptRoot "Start-AutoMount.ps1") }
