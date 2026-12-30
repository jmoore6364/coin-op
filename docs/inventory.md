# Inventory: the document vault

Inventory (plain label "Documents") holds each player's documents: W-9s, certificates of insurance, good standing certificates, formation papers, agreements, contracts, licenses, passports and driver's licenses. Each document has a **type**, a **title** and an optional **expiry date**. Uploading a new file to a document adds a **version**. The latest version is the current one, and older versions stay downloadable.

- Allowed files: PDF, PNG, JPEG, and Word, Excel or PowerPoint (`.docx`, `.xlsx`, `.pptx`, `.doc`, `.xls`, `.ppt`), up to 25 MB. The API decides the type from the file's first bytes, never from the browser. The file name only tells the office formats apart, because they share a container.
- Lists are per player. Every route takes `entityId`. A player not on the account gets 403, and a document that isn't that player's gets 404.
- Deleting is a soft delete. The document leaves the list and can no longer be downloaded, but its files stay in storage.
- Coin-Op doesn't read what's inside the documents: no OCR, no AI, and no ID numbers are pulled out.

API: `GET/POST /api/documents/vault`, `GET/DELETE /api/documents/vault/{id}`, `POST /api/documents/vault/{id}/versions`, `GET /api/documents/vault/{id}/file[?version=n]`. All of them take `?entityId=`. The file is always sent as a download (`Content-Disposition: attachment`) with the stored content type, `nosniff` and `no-store`.

## Encryption at rest

The API encrypts every Inventory file **before** it goes to blob storage (`IFileStore`, Azurite locally), so storage only ever holds ciphertext:

- AES-256-GCM with a random 12-byte nonce for each file. The blob is `COV1`, then the nonce, the 16-byte tag and the ciphertext.
- The associated data names the tenant, the document and the version number. A blob copied onto another document or version won't decrypt.
- Each version records the **key id** it was encrypted with. That's `k` plus the first 12 hex digits of the key's SHA-256, never the key itself. This lets keys rotate.
- The blob's name in storage is `v<n>.bin`. The real file name is kept only in the database.

Receipts and statement PDFs are not covered by this. They are short-lived or read by the intake worker.

### The key

The key is **32 random bytes, base64-encoded**, in the setting `Documents:EncryptionKey`. Never put it in an `appsettings*.json` file or anywhere in the repo.

Make a key:

```powershell
[Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
```

(In Windows PowerShell 5.1, which lacks that method: `$b = New-Object byte[] 32; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b); [Convert]::ToBase64String($b)`.)

Set it in one of these:

- **User secrets** (recommended locally): `dotnet user-secrets set Documents:EncryptionKey "<key>" --project src/CoinOp.Api`
- **Environment**: `Documents__EncryptionKey=<key>`. This is the way in production or SaaS, ideally from a secret store.

**Development without a key:** if no key is set and the API runs in Development, it makes one the first time it's needed. The key goes in `%LOCALAPPDATA%\CoinOp\keys\documents.key`, which is in your profile and outside the repo. You can change the folder with `Documents:KeyFolder`. The API logs a warning each time it starts this way. Outside Development, a missing key is an error: the API won't encrypt with a made-up key.

If you set a key later, files written with the Development key stay readable. In Development the API also loads `documents.key` as an older key.

### Rotating the key

1. Move the current key into the list of older keys: `dotnet user-secrets set Documents:PreviousKeys:0 "<old key>" --project src/CoinOp.Api` (use `:1`, `:2` and so on for more).
2. Set the new key as `Documents:EncryptionKey`.
3. Restart the API. New versions use the new key, and older files are opened with the key their version names.

Don't drop an old key while any file still uses it. Nothing re-encrypts old files yet. A download whose key is missing fails with a message that names the key id.

### Back it up with the data

**Without the key, the files in a backup can't be opened.** The nightly backup (`scripts/backup/backup.ps1`, see [backup.md](backup.md)) copies the key along with the database and blob storage:

- `documents.key`: the Development key, if there is one
- `documents-keys.json`: `Documents:EncryptionKey` and `Documents:PreviousKeys` from the API's user secrets, or from a user or machine `Documents__EncryptionKey` variable

`restore.ps1 -Verify` checks that every key id used by an Inventory file is in the backup. A real restore puts the keys back: the key file into the key folder, and the configured keys into the API's user secrets.

The backup folder then holds both the data and its key. Encryption at rest protects the files where they are stored (blob storage, the Azurite volume). It doesn't protect them in the backup folder, so keep that folder private: your own OneDrive, not a shared one.
