<#
.SYNOPSIS
  Checks or restores a Coin-Op backup made by backup.ps1.

.DESCRIPTION
  -Verify (safe, run it any time): checks the checksums, restores the database into a throwaway
  Postgres container, counts the tables in each Coin-Op schema, lists the blob archive, and
  removes the throwaway container. Live data is not touched.

  Without -Verify: REPLACES the live database and blob storage with the backup. Stop Aspire
  first. Asks you to type RESTORE unless -Force is given.

.EXAMPLE
  .\restore.ps1 -BackupFolder D:\CoinOpBackups\coinop-2026-12-20_020000 -Verify
.EXAMPLE
  .\restore.ps1 -BackupFolder D:\CoinOpBackups\coinop-2026-12-20_020000
#>
param(
    [Parameter(Mandatory)][string]$BackupFolder,
    [switch]$Verify,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')

$BackupFolder = (Resolve-Path $BackupFolder).Path
$manifest = Test-BackupFolder $BackupFolder
Write-Host "Checksums OK. Backup from $($manifest.createdAt), Postgres image $($manifest.postgresImage)."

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
Write-Host "Blob storage restored into $az. Restore finished."
