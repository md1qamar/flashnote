param(
    [switch]$CreateStartMenu
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$exePath = Join-Path $root "dist\FlashNote.exe"
if (-not (Test-Path $exePath)) {
    throw "FlashNote.exe not found at $exePath. Run .\build.ps1 first."
}

$wsh = New-Object -ComObject WScript.Shell

$desktopDir = [Environment]::GetFolderPath("Desktop")
$desktopLnk = Join-Path $desktopDir "FlashNote.lnk"
$sc = $wsh.CreateShortcut($desktopLnk)
$sc.TargetPath = $exePath
$sc.WorkingDirectory = (Split-Path -Parent $exePath)
$sc.IconLocation = "$exePath,0"
$sc.Description = "FlashNote - Ultra-Fast Note Taking Tool"
$sc.Save()
Write-Host "Desktop shortcut created: $desktopLnk" -ForegroundColor Green

if ($CreateStartMenu) {
    $startDir = Join-Path ([Environment]::GetFolderPath("Programs")) "FlashNote"
    New-Item -ItemType Directory -Force -Path $startDir | Out-Null
    $startLnk = Join-Path $startDir "FlashNote.lnk"
    $sc2 = $wsh.CreateShortcut($startLnk)
    $sc2.TargetPath = $exePath
    $sc2.WorkingDirectory = (Split-Path -Parent $exePath)
    $sc2.IconLocation = "$exePath,0"
    $sc2.Description = "FlashNote - Ultra-Fast Note Taking Tool"
    $sc2.Save()
    Write-Host "Start Menu shortcut created: $startLnk" -ForegroundColor Green
}
