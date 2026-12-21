<#
.SYNOPSIS
  Backs up Coin-Op's local data: the Postgres database and the Azurite blob storage.

.DESCRIPTION
  Writes a folder named coinop-<timestamp> under -Destination holding:
    coinopdb.dump    pg_dump custom format (restore with restore.ps1)
    azurite.tar.gz   the Azurite data volume (uploaded documents, receipts, statements)
    manifest.json    SHA-256 of each file, the Postgres image and the time
  Works whether or not Aspire is running: if Postgres is stopped, a temporary container is run
  on its data volume for the dump. Azurite is paused while its files are copied. RabbitMQ is not backed up;
  messages in flight are not records.

  Folders older than -KeepDays are deleted. Each run appends to backup.log in -Destination.

.EXAMPLE
  .\backup.ps1 -Destination D:\CoinOpBackups
#>
param(
    [string]$Destination = $env:COINOP_BACKUP_DIR,
    [int]$KeepDays = 30
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')

if (-not $Destination) { throw 'Give -Destination or set the COINOP_BACKUP_DIR environment variable.' }
New-Item -ItemType Directory -Force $Destination | Out-Null
$log = Join-Path $Destination 'backup.log'

function Write-Log([string]$Message) {
    $line = '{0:yyyy-MM-dd HH:mm:ss}  {1}' -f (Get-Date), $Message
    Write-Host $line
    Add-Content -Path $log -Value $line -Encoding UTF8
}

$target = Join-Path $Destination ('coinop-{0:yyyy-MM-dd_HHmmss}' -f (Get-Date))
$work = Join-Path $target '.work'

try {
    Write-Log "Backup started -> $target"
    New-Item -ItemType Directory -Force $work | Out-Null

    # --- Postgres ---------------------------------------------------------------------
    $session = Start-PostgresSession
    try {
        $pg = $session.Name
        Invoke-PgTool $pg pg_dump -U postgres -d coinopdb -Fc -f /tmp/coinopdb.dump | Out-Null
        Invoke-Docker cp "${pg}:/tmp/coinopdb.dump" (Join-Path $target 'coinopdb.dump') | Out-Null
        Invoke-Docker exec $pg rm -f /tmp/coinopdb.dump | Out-Null
    }
    finally {
        Stop-PostgresSession $session
    }
    $pgImage = $session.Image
    Write-Log "Postgres dumped from $($session.Name) ($pgImage)"

    # --- Azurite blobs ------------------------------------------------------------------
    $az = Find-CoinOpContainer 'coinop-azurite'
    $azWasRunning = Test-ContainerRunning $az
    if ($azWasRunning) { Invoke-Docker pause $az | Out-Null }
    try {
        Invoke-Docker cp "${az}:/data" (Join-Path $work 'azurite') | Out-Null
    }
    finally {
        if ($azWasRunning) { Invoke-Docker unpause $az | Out-Null }
    }
    & tar.exe -czf (Join-Path $target 'azurite.tar.gz') -C (Join-Path $work 'azurite') .
    if ($LASTEXITCODE -ne 0) { throw "tar failed with exit code $LASTEXITCODE" }
    Write-Log "Blob storage copied from $az"

    # --- Manifest -----------------------------------------------------------------------
    Remove-Item -Recurse -Force $work
    $files = Get-ChildItem $target -File | ForEach-Object {
        [ordered]@{ name = $_.Name; bytes = $_.Length; sha256 = (Get-FileHash $_.FullName -Algorithm SHA256).Hash }
    }
    [ordered]@{
        createdAt     = (Get-Date).ToString('o')
        postgresImage = $pgImage
        database      = 'coinopdb'
        files         = @($files)
    } | ConvertTo-Json -Depth 4 | Set-Content (Join-Path $target 'manifest.json') -Encoding UTF8

    # --- Retention ----------------------------------------------------------------------
    $cutoff = (Get-Date).AddDays(-$KeepDays)
    Get-ChildItem $Destination -Directory -Filter 'coinop-*' |
        Where-Object { $_.CreationTime -lt $cutoff -and $_.FullName -ne $target } |
        ForEach-Object { Remove-Item -Recurse -Force $_.FullName; Write-Log "Deleted old backup $($_.Name)" }

    Write-Log 'Backup finished OK'
}
catch {
    Write-Log "Backup FAILED: $($_.Exception.Message)"
    if (Test-Path $target) { Remove-Item -Recurse -Force $target -ErrorAction SilentlyContinue }
    exit 1
}
