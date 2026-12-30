<#
.SYNOPSIS
  Checks or restores a Coin-Op backup made by backup.ps1.

.DESCRIPTION
  -Verify (safe, run it any time): checks the checksums, restores the database into a throwaway
  Postgres container, counts the tables in each Coin-Op schema, checks that every key Inventory
  files were encrypted with is in the backup, lists the blob archive, and removes the throwaway
  container. Live data is not touched.

  Without -Verify: REPLACES the live database and blob storage with the backup, and puts the
  Inventory keys back (the Development key file and/or the API's user secrets). Stop Aspire
  first. Asks you to type RESTORE unless -Force is given.

.EXAMPLE
  .\restore.ps1 -BackupFolder D:\CoinOpBackups\coinop-2026-12-20_020000 -Verify
.EXAMPLE
  .\restore.ps1 -BackupFolder D:\CoinOpBackups\coinop-2026-12-20_020000
#>
param(
    [Parameter(Mandatory)][string]$BackupFolder,
    [switch]$Verify,
    [switch]$Force,
    # Where the API keeps its Development key (Documents:KeyFolder).
    [string]$KeyFolder = ''
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')

$BackupFolder = (Resolve-Path $BackupFolder).Path
$manifest = Test-BackupFolder $BackupFolder
Write-Host "Checksums OK. Backup from $($manifest.createdAt), Postgres image $($manifest.postgresImage)."
if (-not $KeyFolder) { $KeyFolder = Get-DefaultKeyFolder }

# The Inventory keys in the backup, by id: the Development key file and the configured keys.
$backupDevKey = Join-Path $BackupFolder 'documents.key'
$backupKeysJson = Join-Path $BackupFolder 'documents-keys.json'
$backupKeys = if (Test-Path $backupKeysJson) { Get-Content $backupKeysJson -Raw | ConvertFrom-Json } else { $null }
$keyIds = @()
if (Test-Path $backupDevKey) { $keyIds += Get-InventoryKeyId (Get-Content $backupDevKey -Raw) }
if ($backupKeys) { $keyIds += @(@($backupKeys.encryptionKey) + @($backupKeys.previousKeys) | Where-Object { $_ } | ForEach-Object { Get-InventoryKeyId $_ }) }

if ($Verify) {
    $scratch = 'coinop-restore-check-' + [guid]::NewGuid().ToString('N').Substring(0, 8)
    $env:PGPASSWORD = 'restore-check'   # throwaway container, deleted below
    Invoke-Docker run -d --name $scratch -e POSTGRES_PASSWORD=restore-check $manifest.postgresImage | Out-Null
    try {
        Wait-Postgres $scratch
        Invoke-PgTool $scratch createdb -U postgres coinopdb | Out-Null
        Invoke-Docker cp (Join-Path $BackupFolder 'coinopdb.dump') "${scratch}:/tmp/coinopdb.dump" | Out-Null
        Invoke-PgTool $scratch pg_restore -U postgres -d coinopdb --no-owner --exit-on-error /tmp/coinopdb.dump | Out-Null

        $sql = "select table_schema, count(*) from information_schema.tables " +
               "where table_schema not in ('pg_catalog','information_schema') group by 1 order by 1"
        Write-Host "`nTables restored, by schema:"
        Invoke-PgTool $scratch psql -U postgres -d coinopdb -At -F ' : ' -c $sql | ForEach-Object { Write-Host "  $_" }

        # Every key an Inventory file was encrypted with must be in the backup, or that file can't be opened after a restore.
        $hasVault = Invoke-PgTool $scratch psql -U postgres -d coinopdb -At -c "select to_regclass('documents.mt_doc_vaultdocument') is not null"
        $used = @()
        if ($hasVault -eq 't') {
            $usedSql = "select distinct coalesce(v->>'KeyId', v->>'keyId') from documents.mt_doc_vaultdocument d, " +
                       "jsonb_array_elements(coalesce(d.data->'Versions', d.data->'versions')) v"
            $used = @(Invoke-PgTool $scratch psql -U postgres -d coinopdb -At -c $usedSql | Where-Object { $_ })
        }
        $missing = @($used | Where-Object { $keyIds -notcontains $_ })
        Write-Host "Inventory keys in the backup: $(if ($keyIds.Count) { $keyIds -join ', ' } else { 'none' }); used by files: $(if ($used.Count) { $used -join ', ' } else { 'none' })."
        if ($missing.Count -gt 0) { throw "Inventory files were encrypted with key(s) $($missing -join ', '), which this backup does not hold. Back up again after setting the key up (docs/inventory.md)." }
    }
    finally {
        & docker rm -f $scratch | Out-Null
        Remove-Item Env:PGPASSWORD -ErrorAction SilentlyContinue
    }

    $entries = & tar.exe -tzf (Join-Path $BackupFolder 'azurite.tar.gz')
    if ($LASTEXITCODE -ne 0) { throw 'azurite.tar.gz could not be read.' }
    Write-Host "Blob archive readable: $(@($entries).Count) entries."
    Write-Host "`nVerify OK. Nothing live was changed."
    return
}

# --- Real restore -------------------------------------------------------------------------
if (-not $Force) {
    Write-Host 'This REPLACES the live Coin-Op database and blob storage. Stop Aspire first.'
    if ((Read-Host 'Type RESTORE to continue') -ne 'RESTORE') { Write-Host 'Cancelled.'; return }
}

$session = Start-PostgresSession
try {
    $pg = $session.Name
    Invoke-Docker cp (Join-Path $BackupFolder 'coinopdb.dump') "${pg}:/tmp/coinopdb.dump" | Out-Null
    Invoke-PgTool $pg pg_restore -U postgres -d coinopdb --clean --if-exists --exit-on-error /tmp/coinopdb.dump | Out-Null
    Invoke-Docker exec $pg rm -f /tmp/coinopdb.dump | Out-Null
}
finally {
    Stop-PostgresSession $session
}
Write-Host 'Database restored.'

$az = Find-CoinOpContainer 'coinop-azurite'
$azWasRunning = Test-ContainerRunning $az
if ($azWasRunning) { Invoke-Docker stop $az | Out-Null }
try {
    Invoke-Docker run --rm -v coinop-azurite:/data -v "${BackupFolder}:/backup:ro" alpine:3 `
        sh -c 'find /data -mindepth 1 -delete && tar -xzf /backup/azurite.tar.gz -C /data' | Out-Null
}
finally {
    if ($azWasRunning) { Invoke-Docker start $az | Out-Null }
}
Write-Host "Blob storage restored into $az."

# --- Inventory keys ---------------------------------------------------------------------------
# The restored files were encrypted with these keys, so they go back too. A different local key is kept beside it.
if (Test-Path $backupDevKey) {
    New-Item -ItemType Directory -Force $KeyFolder | Out-Null
    $localKey = Join-Path $KeyFolder 'documents.key'
    if ((Test-Path $localKey) -and ((Get-Content $localKey -Raw).Trim() -ne (Get-Content $backupDevKey -Raw).Trim())) {
        $aside = "$localKey.replaced-$('{0:yyyy-MM-dd_HHmmss}' -f (Get-Date))"
        Move-Item $localKey $aside
        Write-Host "The Development key here was different; it was moved to $aside."
    }
    Copy-Item $backupDevKey $localKey -Force
    Write-Host "Development Inventory key restored into $KeyFolder."
}
if ($backupKeys) {
    Write-SecretsKeys $backupKeys
    Write-Host 'Documents:EncryptionKey (and any previous keys) restored into the API user secrets.'
    Write-Host 'If you keep the key in the Documents__EncryptionKey environment variable instead, set it there to the same value.'
}
Write-Host 'Restore finished.'

