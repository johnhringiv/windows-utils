# Registers GameAffinity to start elevated at logon (one UAC prompt now, none after), then starts it.
# Run build.ps1 first. Must be run as administrator.
param([switch]$Uninstall)
#Requires -RunAsAdministrator
$exe  = Join-Path $PSScriptRoot 'GameAffinity.exe'
$user = "$env:USERDOMAIN\$env:USERNAME"

Get-Process GameAffinity -ErrorAction SilentlyContinue | Stop-Process -Force   # app restores affinities on normal exit only
if ($Uninstall) { Unregister-ScheduledTask -TaskName 'GameAffinity' -Confirm:$false -ErrorAction SilentlyContinue; 'GameAffinity removed.'; return }
if (-not (Test-Path $exe)) { throw "Build first: ..\build.ps1" }

$action    = New-ScheduledTaskAction -Execute $exe
$trigger   = New-ScheduledTaskTrigger -AtLogOn -User $user
$trigger.Delay = 'PT10S'
$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest
$settings  = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -MultipleInstances IgnoreNew
Register-ScheduledTask -TaskName 'GameAffinity' -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
Start-ScheduledTask -TaskName 'GameAffinity'
'GameAffinity installed and running.'
