<#
.SYNOPSIS
  Registers a Windows scheduled task that runs backup.ps1 every night.

.DESCRIPTION
  Runs as the current user, only while that user is signed in (Docker Desktop has to be
  running). If the PC was off or asleep at the set time, the task runs as soon as it can.
  Run it again to change the time or destination; -Unregister removes the task.

.EXAMPLE
  .\register-backup-task.ps1 -Destination D:\CoinOpBackups -At 02:00
#>
param(
    [string]$Destination = $env:COINOP_BACKUP_DIR,
    [string]$At = '02:00',
    [int]$KeepDays = 30,
    [switch]$Unregister
)

$ErrorActionPreference = 'Stop'
$taskName = 'Coin-Op nightly backup'

if ($Unregister) {
    Unregister-ScheduledTask -TaskName $taskName -Confirm:$false
    Write-Host "Removed '$taskName'."
    return
}

if (-not $Destination) { throw 'Give -Destination or set the COINOP_BACKUP_DIR environment variable.' }

$script = Join-Path $PSScriptRoot 'backup.ps1'
$arguments = "-NoProfile -ExecutionPolicy Bypass -File `"$script`" -Destination `"$Destination`" -KeepDays $KeepDays"
$action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument $arguments
$trigger = New-ScheduledTaskTrigger -Daily -At $At
$settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Hours 1)

Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Settings $settings `
    -Description 'Backs up the Coin-Op database and blob storage (scripts/backup/backup.ps1).' -Force | Out-Null
Write-Host "Registered '$taskName': daily at $At -> $Destination (keeps $KeepDays days)."
