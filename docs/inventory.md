# Inventory: the document vault

Inventory (plain label "Documents") holds each player's documents: W-9s, certificates of insurance, good standing certificates, formation papers, agreements, contracts, licenses, passports and driver's licenses. Each document has a **type**, a **title** and an optional **expiry date**. Uploading a new file to a document adds a **version**. The latest version is the current one, and older versions stay downloadable.

- Allowed files: PDF, PNG, JPEG, and Word, Excel or PowerPoint (`.docx`, `.xlsx`, `.pptx`, `.doc`, `.xls`, `.ppt`), up to 25 MB. The API decides the type from the file's first bytes, never from the browser. The file name only tells the office formats apart, because they share a container.
- Lists are per player. Every route takes `entityId`. A player not on the account gets 403, and a document that isn't that player's gets 404.
- Deleting is a soft delete. The document leaves the list and can no longer be downloaded, but its files stay in storage.
- Coin-Op doesn't read what's inside the documents: no OCR, no AI, and no ID numbers are pulled out.

## Personal ID documents

Passports, driver's licenses, state IDs and other government IDs (types `Passport`, `DriversLicense`, `StateId`, `GovernmentId`) are **ID documents**. They usually belong to the Personal player, but any player may hold one. Coin-Op keeps only:

- the encrypted file, uploaded by hand,
- the type and a title,
- an optional **holder** (free text such as "Owner", 60 characters at most),
- the expiry date.

**There is no field for the ID number anywhere**: not in the API, the stored document, the page, a packet, an export or the audit log. Nothing reads the file (no OCR, no AI). To keep the number out of the free text too:

- A title or holder that looks like it holds an ID number is refused (400) with a message saying to leave the number out. That means a run of 6 or more digits (spaces, dots or dashes between them count, so `123 45 6789` does), or 1 to 3 letters right before 5 or more digits (`D1234567`, `X-12345`). Dates such as `2027-06-30` or `6/30/2027` are fine.
- Without a title, an ID document takes its file's name, unless that name looks like it holds the number; then it is named by its type ("Passport"). A file name that looks like it holds the number is not kept either: the file is stored and downloaded as `passport.pdf`, `drivers-license.jpg` and so on.
- The holder is only for ID documents; other types get 400 if one is sent.

Extra protection:

- **Not a power-up.** Pinning one gets 409, and the page offers no Pin for it.
- **Not in a vendor packet.** Saving a packet with one gets 400, and the picker leaves them out. If a packet listed one before this rule, it is left out when the packet goes out, with a warning (`IdDocument`).
- **Share links need a yes and last 24 hours.** `POST /api/documents/vault/{id}/links` for an ID document needs `"shareIdDocument": true` in the body, or it gets 409. The link lasts 24 hours (`days` may be left out or 1; more is 400). On the page, tick **Yes, share this ID** first; the yes counts for one link.

Every document response carries `isIdDocument` and `holderLabel`. The upload takes `holderLabel` as a form field.

API: `GET/POST /api/documents/vault`, `GET/DELETE /api/documents/vault/{id}`, `POST /api/documents/vault/{id}/versions`, `GET /api/documents/vault/{id}/file[?version=n]`. All of them take `?entityId=`. The file is always sent as a download (`Content-Disposition: attachment`) with the stored content type, `nosniff` and `no-store`.

## Share links

The owner can make a **share link** for a document from its **Details** panel. Whoever has the link can download the file without signing in, until the link runs out or is revoked.

- A link gives the **current version** (it follows new uploads) or one **pinned version**.
- It lasts **7 days** unless you pick another lifetime, **30 days** at most.
- The link holds a random 32-byte token. Coin-Op stores only the token's SHA-256, so the full address is shown **once**, when you make the link. Copy it then. If it's lost, make a new link and revoke the old one.
- The owner can list a document's links (active, expired or revoked, with how often each was opened) and revoke any of them. Revoking is permanent.
- An expired, revoked or unknown link, or a link to a deleted document, all get the same bare 404. A link never tells anyone why it doesn't work.
- The download is an attachment with `nosniff`, `no-store`, `Referrer-Policy: no-referrer` and `X-Robots-Tag: noindex`. The token is kept out of the request's trace.
- **A link only works where the app can be reached.** Today Coin-Op runs on this computer only, so a link opens on this computer and nowhere else. Sending it to someone elsewhere won't work until the app is hosted.

API: `POST /api/documents/vault/{id}/links` (body `{ "version": null, "days": 7 }`, both optional; an ID document also needs `"shareIdDocument": true`, see above) returns the link and its `url`. `GET /api/documents/vault/{id}/links` lists them, and `DELETE /api/documents/vault/{id}/links/{linkId}` revokes one. All of these take `?entityId=`. The link itself is `GET /api/documents/shared/{token}`.

## Audit log

Each document keeps an append-only log: entries are added and never changed or removed. The Details panel shows it, newest first.

| Action | When |
| --- | --- |
| `Uploaded` | The document's first file |
| `NewVersion` | Each later file |
| `Viewed` | The owner downloaded a version |
| `LinkCreated` | A share link was made |
| `LinkOpened` | Someone downloaded the file through a share link |
| `LinkRevoked` | A share link was revoked |
| `Sent` | The file went out in a vendor packet: downloaded in its ZIP, or in a packet's share link |
| `ExpiryChanged` | The owner changed or cleared the expiry date without a new file |
| `Deleted` | The document was deleted |

Each entry records when it happened, the version it was about, the link for link actions, and the packet for `Sent` and for opens through a packet's link. For the owner's actions it records who did it (the user's id). For a download through a link it records only `link` and the link's id. No IP address or browser details are kept. A deleted document's log stays in the database but is no longer served.

API: `GET /api/documents/vault/{id}/audit?entityId=`.

## Power-ups

Power-ups are pinned documents, the ones people keep asking for (W-9, certificate of insurance, good standing). They show as a strip at the top of the Inventory page, in an order you choose. Each one has two one-click actions:

- **Download**: the current version, logged as `Viewed`.
- **Copy share link**: makes a share link for the current version that lasts 7 days, and copies its address to the clipboard. It's logged as `LinkCreated`, and you can revoke it from the document's Details panel. If the browser blocks the clipboard, the address shows so you can copy it by hand.

Pin and unpin from the document list. Use the arrows in the strip to change the order. Each player has its own power-ups, with at most 12 per player. Deleting a document removes it from the strip.

API: `GET /api/documents/vault/power-ups` lists them in order. `PUT /api/documents/vault/{id}/power-up` (body `{ "position": 0 }`, optional) pins a document at that position, counting from 0, or moves it there. Without a position, a new power-up goes last and one already pinned stays where it is. `DELETE /api/documents/vault/{id}/power-up` unpins it. Both return the power-ups in their new order. A 13th power-up gets 409, and so does a change that clashes with another change made at the same moment. All of these take `?entityId=`.

## Vendor packets

A vendor packet is a saved set of one player's documents that go out together, in order: the W-9, good standing, formation papers and an agreement a client asks for. Each packet has a **name**, an optional **recipient** (free text, such as the client's name; nothing links it to the Clients area yet) and up to 25 documents, each once. Make, edit and delete packets in the **Vendor packets** card on the Inventory page.

- **Get packet** downloads one ZIP named after the packet. It holds the **current version** of each document, decrypted, named `01 - <title>.<ext>`, `02 - …` in the packet's order.
- **Share link** makes one link for the whole packet that lasts 7 days (1 to 30 through the API). It gives the ZIP of the current versions of the documents that went in, so it follows new uploads. As for a document's link, only the token's SHA-256 is kept, the address is shown once, and an expired, revoked or unknown link gets a bare 404. **Links** on the packet lists them with how often each was opened, and revokes them. Deleting the packet stops its links. A link only works where the app can be reached.
- **Warnings first.** If a listed document was deleted (or is no longer the player's), it is left out. If it is past its expiry date, it goes in as it is. Either way the page shows the warnings and asks before anything goes out. A packet whose documents were all deleted can't go out (409).
- Each send records `Sent` in each document's audit log (with the version and the packet) and publishes `PacketSent` through the outbox: tenant, player, packet, recipient, the documents that went in, and whether it went as a download or a link. Nothing consumes it yet. Nothing is emailed: sending means a download or a link. Opening a packet link records `LinkOpened` in each document's log.

API: `GET/POST /api/documents/packets`, `PUT/DELETE /api/documents/packets/{id}` (body `{ "name": "…", "recipientLabel": null, "documentIds": [ … ] }`). `GET /api/documents/packets/{id}/check` says what the ZIP would hold now and gives the warnings, without changing anything. `GET /api/documents/packets/{id}/zip` is the ZIP. `POST /api/documents/packets/{id}/links` (body `{ "days": 7 }`, optional), `GET /api/documents/packets/{id}/links` and `DELETE /api/documents/packets/{id}/links/{linkId}` handle the packet's links. All of these take `?entityId=`. The link itself is `GET /api/documents/shared/packets/{token}`.

## Expiring items

A document with an expiry date is **expiring** from 30 days before that date through the date itself, and **expired** the day after. In the document list and the power-up strip, an expiring document gets a pulsing warning badge ("expires in 12 days"), and an expired one gets a red "expired" badge. With reduced motion turned on in the system settings, the badge stays but doesn't pulse. The list header counts how many documents are expiring and how many are expired. These are counts of documents, never money.

The badge stays until the document is **refreshed**:

- **New version** with a later expiry date, such as a renewed certificate. A new version without a date keeps the old date.
- **Expiry** on the row changes the date without a new file, or clears it with **It does not expire**. The change is logged as `ExpiryChanged`.

Every document response carries `expiry` (`None`, `Current`, `Expiring` or `Expired`) and `daysToExpiry`, using the API's clock, so the page and the API always agree.

A background check runs about a minute after the API starts, then every 6 hours. It publishes `DocumentExpiring` through the outbox once per document per expiry date: tenant, player, document, title, type and expiry date. The event goes out once the document is 30 days or less from its expiry date. A new date counts as a new expiry date and gets its own event when it comes near. Deleted documents get none, and so do documents uploaded after their expiry date has passed. Levels turns each one into a Renewal deadline (docs/levels.md), and its "Check now" runs the same check at once. Set `CoinOp:Documents:ExpiryCheck` to `false` to turn the timer off. The tests do this and run the check themselves.

API: `PUT /api/documents/vault/{id}/expiry?entityId=` (body `{ "expiresOn": "2027-06-30" }`, or `null` for no expiry). It returns the document.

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
