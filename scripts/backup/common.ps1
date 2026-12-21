# Helpers shared by backup.ps1 and restore.ps1. Dot-source it; it does nothing on its own.

function Invoke-Docker {
    $output = & docker @args
    if ($LASTEXITCODE -ne 0) { throw "docker $($args -join ' ') failed with exit code $LASTEXITCODE" }
    $output
}

# Aspire names containers with a random suffix (postgres-7dcf0fe1), so find them by their named volume.
function Find-CoinOpContainer([string]$Volume) {
    $name = Invoke-Docker ps -a --filter "volume=$Volume" --format '{{.Names}}' | Select-Object -First 1
    if (-not $name) { throw "No container uses the volume $Volume. Start Coin-Op once with Aspire first." }
    $name
}

function Test-ContainerRunning([string]$Name) {
    (Invoke-Docker inspect -f '{{.State.Running}}' $Name) -eq 'true'
}

# Returns a container where Postgres is running on Coin-Op's data: Aspire's own container if it is
# up, otherwise a temporary one on the same volume and image. Aspire's stopped containers can't be
# started outside Aspire (their network is gone). Pass the result to Stop-PostgresSession when done.
function Start-PostgresSession {
    $pg = Find-CoinOpContainer 'coinop-postgres'
    # Aspire generated the password and keeps it in the container's settings. Keep it in this
    # process's environment only; `docker exec -e PGPASSWORD` reads it from there, so it never
    # appears on a command line or in the log.
    $env:PGPASSWORD = Invoke-Docker inspect -f '{{range .Config.Env}}{{println .}}{{end}}' $pg |
        Where-Object { $_ -like 'POSTGRES_PASSWORD=*' } | ForEach-Object { $_.Substring('POSTGRES_PASSWORD='.Length) } |
        Select-Object -First 1
    if (Test-ContainerRunning $pg) {
        Wait-Postgres $pg
        return [pscustomobject]@{ Name = $pg; Temporary = $false; Image = (Invoke-Docker inspect -f '{{.Config.Image}}' $pg) }
    }
    $image = Invoke-Docker inspect -f '{{.Config.Image}}' $pg
    # Filter here, not in the Go template: Windows PowerShell drops inner double quotes from native args.
    $mount = Invoke-Docker inspect -f '{{range .Mounts}}{{.Name}}={{.Destination}}{{println}}{{end}}' $pg |
        Where-Object { $_ -like 'coinop-postgres=*' } | ForEach-Object { $_.Substring('coinop-postgres='.Length) } |
        Select-Object -First 1
    if (-not $mount) { throw "$pg does not mount the coinop-postgres volume." }
    $temp = 'coinop-backup-pg-' + [guid]::NewGuid().ToString('N').Substring(0, 8)
    # The data directory already exists, so the image skips first-run setup and needs no password.
    Invoke-Docker run -d --name $temp -v "coinop-postgres:$mount" $image | Out-Null
    try { Wait-Postgres $temp } catch { & docker rm -f $temp | Out-Null; throw }
    [pscustomobject]@{ Name = $temp; Temporary = $true; Image = $image }
}

function Stop-PostgresSession($Session) {
    try {
        if ($Session -and $Session.Temporary) {
            Invoke-Docker stop $Session.Name | Out-Null   # clean shutdown before the volume is released
            Invoke-Docker rm $Session.Name | Out-Null
        }
    }
    finally {
        Remove-Item Env:PGPASSWORD -ErrorAction SilentlyContinue
    }
}

# Runs a Postgres client tool in the container, passing PGPASSWORD from this process's environment.
# Usage: Invoke-PgTool <container> <tool> <args...>. No named parameters on purpose: PowerShell would
# read tool flags such as psql's -c as abbreviations of them.
function Invoke-PgTool {
    Invoke-Docker exec -e PGPASSWORD @args
}

function Wait-Postgres([string]$Name, [int]$Seconds = 60) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $deadline) {
        # Under ErrorActionPreference Stop, Windows PowerShell turns redirected stderr into an error.
        try { & docker exec $Name pg_isready -U postgres -q 2>$null; if ($LASTEXITCODE -eq 0) { return } } catch { }
        Start-Sleep -Seconds 1
    }
    throw "Postgres in $Name did not become ready within $Seconds seconds."
}

function Test-BackupFolder([string]$Folder) {
    $manifestPath = Join-Path $Folder 'manifest.json'
    if (-not (Test-Path $manifestPath)) { throw "$Folder has no manifest.json; it is not a complete backup." }
    $manifest = Get-Content $manifestPath -Raw | ConvertFrom-Json
    foreach ($file in $manifest.files) {
        $hash = (Get-FileHash (Join-Path $Folder $file.name) -Algorithm SHA256).Hash
        if ($hash -ne $file.sha256) { throw "$($file.name) does not match its checksum; the backup is damaged." }
    }
    $manifest
}
