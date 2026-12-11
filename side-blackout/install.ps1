# Adds SideBlackout to your Startup folder and starts it. Run build.ps1 first. No admin needed.
param([switch]$Uninstall)
$exe = Join-Path $PSScriptRoot 'SideBlackout.exe'
$lnk = Join-Path ([Environment]::GetFolderPath('Startup')) 'SideBlackout.lnk'

Get-Process SideBlackout -ErrorAction SilentlyContinue | Stop-Process -Force
if ($Uninstall) { Remove-Item $lnk -ErrorAction SilentlyContinue; 'SideBlackout removed.'; return }
if (-not (Test-Path $exe)) { throw "Build first: ..\build.ps1" }

$s = (New-Object -ComObject WScript.Shell).CreateShortcut($lnk)
$s.TargetPath = $exe
$s.Description = 'Ctrl+Alt+B toggles side monitor blackout'
$s.Save()
Start-Process $exe
'SideBlackout installed. Press Ctrl+Alt+B to toggle.'
