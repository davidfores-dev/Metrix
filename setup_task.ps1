$exe = "C:\Users\david\Documents\Metrix\Metrix.App\bin\Release\net10.0-windows\Metrix.App.exe"
$action = New-ScheduledTaskAction -Execute $exe
$principal = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive -RunLevel Highest
$trigger = New-ScheduledTaskTrigger -AtLogOn
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Days 0)
Register-ScheduledTask -TaskName "Metrix" -Action $action -Principal $principal -Trigger $trigger -Settings $settings -Force
Write-Output "Task registered."
