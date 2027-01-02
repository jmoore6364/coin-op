# PDF-only statements (#21)

Some accounts export no CSV or OFX, only a PDF statement. On the Coins page, open **Import** for the account and
pick the PDF instead of a CSV or OFX file, then **Send PDF for reading**. The intake worker
(`src/CoinOp.Intake.Worker`) reads the transaction rows from it with the Claude API and sends them back. Every row
then waits under **PDF statements** in the import panel until you review it: nothing enters the ledger until you
approve it.

## How it works

1. `POST /api/ledger/accounts/{id}/pdf-statements` takes the upload (a PDF by its first bytes, 10 MB at most). The
   file name is masked, since statement file names often carry the account number.
2. The ledger asks the Documents module to keep the file (`StoreStatementPdf`; Documents owns every file). Documents
   answers with a **read link**: a URL to that one file that runs out after an hour (ASP.NET Data Protection, time
   limited).
3. The ledger records the statement as **reading** and publishes `StatementPdfReceived` through the outbox over
   RabbitMQ (queue `coinop.intake.statements`), with the account kind so the reader knows which way charges go.
4. The worker fetches the file through the link and sends it to the Claude API (model `claude-opus-5-5`, streamed,
   structured outputs: a list of rows with date, description and signed amount in cents, and a note). Every
   description and the note are **masked** (in any run of more than four digits, all but the last four become `•`),
   rows that cannot be right (no date, a date in the future, no amount) are left out and counted.
5. The worker publishes `StatementPdfRead` on `coinop.intake.results`. The ledger checks and masks the rows again and
   the statement becomes **needs review**, **unreadable** or **not set up**.
6. In the review table you can correct each row's date, description and amount, and leave rows out. Rows already in
   the ledger (from a CSV, OFX or an earlier PDF) are marked **already imported** and start left out.
   **Approve** (`POST /api/ledger/pdf-statements/{id}/approve`) imports the approved rows through the same
   `StatementImported` path and dedupe as a CSV import (#11); rows already there are skipped, and a closed month
   refuses the whole statement.
7. Once rows are approved, or the statement is **discarded**, the ledger publishes `StatementPdfFinished` and the
   Documents module deletes the PDF. A statement can carry the full account number, so it is not kept longer than
   the review. **Read again** sends an unreadable (or not set up) statement back to the worker with a fresh link.

The worker only logs statement ids, outcomes and row counts, never what a statement says.

## Setting up the API key

PDF statements use the same key as receipt reading (see [receipt-reading.md](receipt-reading.md)): user secrets
`Anthropic:ApiKey` on the worker project, or the `ANTHROPIC_API_KEY` environment variable. The key is never
committed. Without one the worker does not fail: every PDF statement comes back as **not set up**, and the import
panel says that PDF reading is not set up. After setting the key, restart the AppHost and use **Read again**.

Notes:

- Statement PDFs are sent to the Claude API to be read, and API usage is billed to the Console organization the key
  belongs to.
- A very long statement can be too long to read in one reply: it is marked unreadable with a note. Import a CSV or
  OFX file instead, or split the PDF.
- The request uses server-side refusal fallbacks (`fallbacks: "default"`). A refusal or a request the API turns down
  leaves the statement unreadable with a note. The API being busy or not reached (429, 5xx, the network, a timeout)
  is tried again a few times first, then the statement is unreadable with the reason (#52, docs/document-intake.md).

## Settings (`CoinOp:Statements` in the worker's configuration)

| Setting  | Default           | Meaning                                                                          |
|----------|-------------------|----------------------------------------------------------------------------------|
| `Reader` | `Claude`          | `Claude` (Claude API when a key is set, else "not set up") or `Sample`.          |
| `Model`  | `claude-opus-5-5` | The Claude model used for reading.                                               |

Read links use `CoinOp:Receipts:ApiBaseUrl`. Previews and the Playwright tests (`COINOP_SAMPLE_DATA=1`) use the
`Sample` reader: three made-up rows last month, never a call to the Claude API (a file named `unreadable` reads as
nothing, one named `not-set-up` as if there were no key). Unit and integration tests use fakes.
