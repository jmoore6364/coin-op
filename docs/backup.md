# Backup and restore

Coin-Op keeps its data in two Docker volumes that Aspire creates:

| Volume | Holds | Backed up as |
| --- | --- | --- |
| `coinop-postgres` | every module's database schema, including the Ledger and Clients event streams | `coinopdb.dump` (pg_dump custom format) |
| `coinop-azurite` | uploaded files: receipts, statements, Inventory documents | `azurite.tar.gz` |

Inventory documents are encrypted before they're stored ([inventory.md](inventory.md)), so the backup also takes **the key**. Without it, the restored documents can't be opened:

| Where the key is | Backed up as |
| --- | --- |
| Development key file `%LOCALAPPDATA%\CoinOp\keys\documents.key` (change it with `-KeyFolder`) | `documents.key` |
| `Documents:EncryptionKey` / `Documents:PreviousKeys` in the API's user secrets, or a user or machine `Documents__EncryptionKey` variable | `documents-keys.json` |

Only those settings are copied from user secrets. Other secrets, such as the Gmail OAuth client or API keys, are not. The manifest lists the key **ids**, never the keys. If no key is found, the log says `WARNING: no Inventory key found`.

The backup folder holds the key next to the data, so keep it private (your own OneDrive folder is fine; a shared one is not).

RabbitMQ (`coinop-rabbitmq`) is not backed up. It holds only messages in flight, and the Wolverine outbox in Postgres covers those.

The scripts are in `scripts/backup/` and run in Windows PowerShell 5.1 or PowerShell 7. Docker Desktop must be running. Aspire doesn't need to be: if Postgres is stopped, the scripts run a temporary container on its volume.

## Back up

```powershell
.\scripts\backup\backup.ps1 -Destination D:\CoinOpBackups
```

Each run writes a `coinop-<date>_<time>` folder. It holds the database and blob files, the Inventory key files, and a `manifest.json` with their SHA-256 checksums. It deletes folders older than 30 days (change this with `-KeepDays`) and appends a line to `backup.log` in the destination. You can also set `COINOP_BACKUP_DIR` in place of `-Destination`.

Put the destination somewhere other than the PC's own drive, such as an external drive or a cloud-synced folder, so one disk failure can't take both copies.

## Every night

```powershell
.\scripts\backup\register-backup-task.ps1 -Destination D:\CoinOpBackups -At 02:00
```

This registers a Windows scheduled task called "Coin-Op nightly backup" for the current user. If the PC is off or asleep at that time, the task runs as soon as it can. Run the script again to change the time or destination. To remove the task, run it with `-Unregister`.

Check `backup.log` now and then. A failed run logs `Backup FAILED` with the reason.

## Check a backup (safe)

```powershell
.\scripts\backup\restore.ps1 -BackupFolder D:\CoinOpBackups\coinop-2026-12-20_020000 -Verify
```

This checks the checksums and restores the database into a throwaway Postgres container. It prints the table count for each schema, then checks that every key an Inventory file was encrypted with is in the backup, and fails if one is missing. Last, it checks that the blob archive can be read and deletes the container. Live data is not touched. Do this after setting up a new destination, and again from time to time.

## Restore for real

1. Stop Aspire (Ctrl+C in the terminal running the AppHost).
2. Run:
   ```powershell
   .\scripts\backup\restore.ps1 -BackupFolder D:\CoinOpBackups\coinop-2026-12-20_020000
   ```
   Type `RESTORE` when it asks. This replaces the database contents (`pg_restore --clean`) and the whole blob volume. It also puts the Inventory keys back: `documents.key` into the key folder, keeping a different local key beside it as `documents.key.replaced-<date>`, and `documents-keys.json` into the API's user secrets. If you keep the key in the `Documents__EncryptionKey` environment variable, set it there yourself.
3. Start Aspire again and check the app.

**On a new PC:** run `dotnet run --project src/CoinOp.AppHost` once so Aspire creates the containers and volumes, stop it, then restore. Copy `src/CoinOp.Api/appsettings.Local.json` across separately. It is not in git or in the backup. The restore brings the Inventory key with it.
