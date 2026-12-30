<#
.SYNOPSIS
  Backs up Coin-Op's local data: the Postgres database, the Azurite blob storage and the key Inventory
  files are encrypted with.

.DESCRIPTION
  Writes a folder named coinop-<timestamp> under -Destination holding:
    coinopdb.dump    pg_dump custom format (restore with restore.ps1)
    azurite.tar.gz   the Azurite data volume (uploaded documents, receipts, statements)
    documents.key    the Development Inventory key, when there is one (docs/inventory.md)
    documents-keys.json  Documents:EncryptionKey and Documents:PreviousKeys from user secrets or the
                     environment, when set there
    manifest.json    SHA-256 of each file, the Postgres image and the time
  Works whether or not Aspire is running: if Postgres is stopped, a temporary container is run
  on its data volume for the dump. Azurite is paused while its files are copied. RabbitMQ is not backed up;
  messages in flight are not records. Inventory files are encrypted, so the key goes with them: without it
  the restored files could not be opened. Keep the destination private (it holds the key next to the data).

  Folders older than -KeepDays are deleted. Each run appends to backup.log in -Destination.

.EXAMPLE
  .\backup.ps1 -Destination D:\CoinOpBackups
#>
param(
    [string]$Destination = $env:COINOP_BACKUP_DIR,
    [int]$KeepDays = 30,
    # Where the API keeps its Development key (Documents:KeyFolder).
    [string]$KeyFolder = ''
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

    # --- Inventory encryption keys --------------------------------------------------------
    if (-not $KeyFolder) { $KeyFolder = Get-DefaultKeyFolder }
    $keyIds = @()
    $devKey = Join-Path $KeyFolder 'documents.key'
    if (Test-Path $devKey) {
        Copy-Item $devKey (Join-Path $target 'documents.key')
        $keyIds += Get-InventoryKeyId (Get-Content $devKey -Raw)
    }
    $configured = Read-SecretsKeys
    $fromEnv = [Environment]::GetEnvironmentVariable('Documents__EncryptionKey', 'User')
    if (-not $fromEnv) { $fromEnv = [Environment]::GetEnvironmentVariable('Documents__EncryptionKey', 'Machine') }
    if ($fromEnv) {
        if (-not $configured) { $configured = [ordered]@{ encryptionKey = $null; previousKeys = @() } }
        # The environment wins over user secrets in the app, so it is the current key; a different secrets key stays readable.
        if ($configured.encryptionKey -and $configured.encryptionKey -ne $fromEnv) { $configured.previousKeys = @($configured.previousKeys) + $configured.encryptionKey }
        $configured.encryptionKey = $fromEnv
    }
    if ($configured) {
        $configured | ConvertTo-Json -Depth 3 | Set-Content (Join-Path $target 'documents-keys.json') -Encoding UTF8
        $keyIds += @(@($configured.encryptionKey) + @($configured.previousKeys) | Where-Object { $_ } | ForEach-Object { Get-InventoryKeyId $_ })
    }
    $keyIds = @($keyIds | Select-Object -Unique)
    if ($keyIds.Count -gt 0) { Write-Log "Inventory keys copied: $($keyIds -join ', ')" }
    else { Write-Log 'WARNING: no Inventory key found (docs/inventory.md); encrypted documents could not be opened after a restore' }

    # --- Manifest -----------------------------------------------------------------------
    Remove-Item -Recurse -Force $work
    $files = Get-ChildItem $target -File | ForEach-Object {
        [ordered]@{ name = $_.Name; bytes = $_.Length; sha256 = (Get-FileHash $_.FullName -Algorithm SHA256).Hash }
    }
    [ordered]@{
        createdAt     = (Get-Date).ToString('o')
        postgresImage = $pgImage
        database      = 'coinopdb'
        inventoryKeys = @($keyIds)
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
