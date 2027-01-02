# Reading Inventory documents (Phase 4, #47)

Every document uploaded to Inventory, except a personal ID, is sent to the intake worker (`src/CoinOp.Intake.Worker`)
to be read. The worker has no database: it gets the file through a short-lived read link.

## How it works

1. The upload (or a new version) is saved and `IntakeRequested` is published in the same transaction, through
   Wolverine's outbox, on RabbitMQ queue `coinop.intake.requests`. The message carries a **read link**
   (`/api/documents/vault/{id}/read-file?token=...`) and when it runs out (one hour). The token is ASP.NET Data
   Protection, time limited, and names the tenant, the entity, the document and the version: it serves that one file
   and nothing else. The file is decrypted only when it is streamed through the link.
2. The worker fetches the file, reads it, masks every text (`AccountNumbers.Mask`: only the last four digits of any
   number survive) and sends `IntakeCompleted` back on `coinop.intake.results`. It logs ids and counts only.
3. The document's **intake status** is shown as a pill on the Inventory list:

   | Status                | Meaning                                                                   |
   |-----------------------|---------------------------------------------------------------------------|
   | Waiting to be read    | Sent to the worker; the page looks again every few seconds.               |
   | Read - needs review   | Fields were read and wait for review (review queue: later in Phase 4).    |
   | Filed / Rejected      | Set from the review queue (later in Phase 4).                             |
   | Couldn't read         | Nothing was read; the reason is shown under the pill.                     |
   | Skipped (personal ID) | A driver's license, passport, state or other government ID: never sent.   |

4. **Read again** sends the document once more with a fresh link. Only the answer to the newest request counts.
   If a link ran out before the worker got to it, the API sends the document again on its own, once; after that it
   is "Couldn't read" until Read again.

Until document extraction is set up (#48) the worker answers every document with kind `Unknown` and no fields, so
documents end up as "Couldn't read" with the note "Automatic reading of documents is not set up yet."

## Personal IDs

Personal ID documents are never sent to the Claude API. The API does not publish `IntakeRequested` for them (new
upload, new version or Read again), their read link serves nothing, and the worker refuses one anyway if it ever
arrived. Only the file and the expiry date you type in are kept.
