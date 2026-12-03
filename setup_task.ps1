$exe = "C:\Users\david\Documents\HardwareHud\HardwareHud\HardwareHud.App\bin\Release\net10.0-windows\HardwareHud.App.exe"
$action = New-ScheduledTaskAction -Execute $exe
$principal = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive -RunLevel Highest
$trigger = New-ScheduledTaskTrigger -AtLogOn
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Days 0)
Register-ScheduledTask -TaskName "HardwareHud" -Action $action -Principal $principal -Trigger $trigger -Settings $settings -Force
Write-Output "Task registered."
