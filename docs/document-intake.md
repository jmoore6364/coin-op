# Reading Inventory documents (Phase 4, #47, #48, #49, #50)

Every document uploaded to Inventory, except a personal ID, is sent to the intake worker (`src/CoinOp.Intake.Worker`)
to be read. The worker has no database: it gets the file through a short-lived read link.

## How it works

1. The upload (or a new version) is saved and `IntakeRequested` is published in the same transaction, through
   Wolverine's outbox, on RabbitMQ queue `coinop.intake.requests`. The message carries a **read link**
   (`/api/documents/vault/{id}/read-file?token=...`) and when it runs out (one hour). The token is ASP.NET Data
   Protection, time limited, and names the tenant, the entity, the document and the version: it serves that one file
   and nothing else. The file is decrypted only when it is streamed through the link.
2. The worker fetches the file, reads it, masks every text (`AccountNumbers.Mask`: only the last four digits of any
   number survive) and answers on `coinop.intake.results`. A document that was read comes back as one
   `DocumentClassified` (the kind, its confidence, the fields and how many deadlines follow) plus one
   `DeadlineSuggested` per suggested deadline. A document that was not read (couldn't read, skipped, a personal ID)
   comes back as `IntakeCompleted`, with no fields. It logs ids and counts only.
3. The document's **intake status** is shown as a pill on the Inventory list:

   | Status                | Meaning                                                                   |
   |-----------------------|---------------------------------------------------------------------------|
   | Waiting to be read    | Sent to the worker; the page looks again every few seconds.               |
   | Read - needs review   | Fields were read and wait in the review queue (**Loot** / To review).     |
   |                       | "Looks like" names the kind; **What was read** shows the fields, how sure |
   |                       | the reader was of each, and the suggested deadlines.                      |
   | Filed / Rejected      | Confirmed or rejected in the review queue.                                |
   | Couldn't read         | Nothing was read; the reason is shown under the pill.                     |
   | Skipped (personal ID) | A driver's license, passport, state or other government ID: never sent.   |
   |                       | Also a document that turned out to look like one: nothing read is kept.   |

4. **Read again** sends the document once more with a fresh link. Only the answer to the newest request counts.
   If a link ran out before the worker got to it, the API sends the document again on its own, once; after that it
   is "Couldn't read" until Read again.

## Extraction per document type (#48)

The worker reads a document in two steps, each a call to the Claude API with **structured outputs**
(`BetaJsonOutputFormat` with a JSON schema), so the reply is always the JSON the schema asks for:

1. **Classify.** The file goes with the type the owner filed it as (a hint) and the question "which kind is this?".
   The answer is one of `Contract`, `W9`, `CertificateOfInsurance`, `Invoice`, `Receipt`, `BankStatement`,
   `GovernmentId` or `Other`, with a confidence.
2. **Read that kind** with its own schema (`src/CoinOp.Intake.Worker/Documents/DocumentFields.cs`). Every field
   comes back with a value (or null: the model is told never to guess) and a confidence from 0 to 1.

| Kind                     | Fields                                                                              | Suggested deadlines                          |
|--------------------------|-------------------------------------------------------------------------------------|----------------------------------------------|
| Contract                 | client, title, start and end dates, renewal and notice terms, notice date (if stated), billing in the Worlds shape: Retainer (amount, monthly/quarterly, due day), Hourly (rate, monthly/every two weeks) or Milestone, only where clear | notice date, end date |
| W-9                      | name, business name, tax classification, tax ID **last four digits only**, signed date | a yearly check, a year after it was signed |
| Certificate of insurance | insurer, insured, policy type, effective and expiry dates                           | expiry date                                  |
| Invoice                  | issuer, invoice number, amount (cents), issue and due dates                         | due date                                     |
| Receipt                  | handed to the receipt reader (#19): merchant, date, total, currency                 | none                                         |
| Bank statement           | classified only: import it under Coins to read its rows                            | none                                         |
| Government ID            | **nothing**: reading stops at the classification                                    | none                                         |
| Other                    | title, document date, expiry date                                                   | expiry date                                  |

The answer then goes through pure checks before anything is sent back: dates must be real `YYYY-MM-DD` days
(2000 to 2100; a receipt's, an invoice's issue or a W-9's signed date not in the future), amounts whole
non-negative cents (at most ten million dollars), choices one of the listed values, and an end before its start
(a contract's end, a certificate's expiry, an invoice's due date) is dropped with a note. Only deadlines from today
on are suggested. They travel as `DeadlineSuggested` messages and are shown under **What was read** and in the
review queue: nothing is created in Levels and nothing is filed until the owner confirms it there.

To check how well the classifier and readers do before changing a prompt, schema or model, run the extraction
evaluation set: made-up samples and your own documents, kept outside git (docs/intake-eval.md, #51).

## The review queue (#50)

**Loot** (plain name **To review**, `/review`) lists the selected player's documents that were read and wait for the
owner, newest first. Home's "Needs you this week" shows one line per player: "N documents to review". Each item shows
the document (with a download link), the kind and how sure the reader was, every field read with its confidence, and
the suggested deadlines.

- **Review** opens a form filled in from what was read: the kind (change it if the reader got it wrong; the title,
  document date and expiry follow the new kind), the title, the date on the document, the expiry date, and each
  suggested deadline with a checkbox (uncheck to leave it out), its title and its date, all editable.
- **Confirm and file** files the document in Inventory (its type, title, expiry and document date as confirmed,
  status Filed) and, for each deadline kept, publishes `DocumentDeadlineConfirmed`. Levels consumes it and adds the
  deadline "from Inventory", keyed on the document and the date like the document's own expiry notice: a
  redelivery, a second confirm or the expiry sweep never makes a second one, and a deadline deleted or completed is
  never made again.
- **Contracts** also need a client and the terms (billing in Worlds' shape). The client is picked from the player's
  clients (the one named as read is picked when the name matches) or a new one is named. Confirming publishes
  `ContractDocumentConfirmed`; Worlds consumes it and starts a **Draft** contract, creating the client if needed. It
  is never signed from here: sign it in Worlds. Documents never references Clients; the event is the only link.
- **Receipts and bank statements are simply filed** in Inventory as documents, with no deadlines. Matching a receipt
  to a charge is done under Tickets (Receipts); importing a statement's rows under Coins (Money).
- **Reject** (after a confirm) files nothing: the document stays in Inventory with status Rejected, and the
  suggestions are dropped. **Read again** in Inventory can send it to be read once more.

Redelivery is safe: each `DeadlineSuggested` is stored under an id made from the request and its index, so a second
copy overwrites the first, and messages for an older request (after Read again), for a document already reviewed, or
for a personal ID are ignored. A `DocumentClassified` that names a government ID marks the document Skipped and keeps
nothing read. The API checks the confirmation again (kinds, titles up to 120 characters, dates, billing) and masks
every title and name like any value read. Filed and "What was read rejected" entries are added to the document's
history.

### Personal IDs and numbers that are never kept

- A document filed as a personal ID is never sent (see below).
- If the classifier says a document looks like a government ID, the worker stops: nothing more is asked, the
  answer carries no fields and no deadlines, the API keeps nothing read (even if a worker sent some) and the
  document is "Skipped (personal ID)" with "Enter its expiry date yourself."
- The model is told never to write out an SSN, EIN or other tax ID, an ID number, or an account, routing or card
  number; a W-9's tax ID is asked for as its last four digits only, and only those are kept.
- Every text value, title and note is masked with `AccountNumbers.Mask` in the worker and again in the API before
  it is stored: only the last four digits of any number survive. The one exception is one of the amount fields the
  worker reads (`amountCents`, `hourlyRateCents`, `totalCents`: `IntakeFields.AmountNames`) holding a plain whole
  number of at most ten digits, which is a number of cents, not an identifier (`IntakeFields.MaskValue`). Any other
  name, even one ending in `Cents`, is masked like text, so a worker bug cannot store a whole number.
- How numbers are found (#49), in `src/CoinOp.Contracts/Documents/AccountNumbers.cs`:
  - digits joined by single spaces, dashes (also en and em dashes), dots, slashes or underscores, by two or three
    spaces or line breaks, or by a dash with spaces around it are one number: `000-45-6789`, `000 45 6789`,
    `000 - 45 - 6789`, `00-1234567`, `4111  1111  1111  1111` and `0001234567` all keep only their last four digits;
  - after a label (SSN, social security, EIN, TIN, ITIN, tax ID, account, acct, routing, ABA, card, license, DL,
    passport, ID), the number that follows keeps only its last four digits even with letters mixed in
    (`License A0B1C2D3E4` becomes `License A•B1C2D3E4`);
  - what is left alone: dates (`2027-02-01`, `12/25/2026`), amounts (`1,250.00`, `1234.56`, `Item 1234 56.78`), short
    numbers of four digits or fewer (`Net 30`, `INV-1042`), and in documents and receipts a reference written letters,
    a year and up to four digits (`INV-2027-0042`; at most eight digits, fewer than any SSN, tax ID, routing or card
    number, and never after a label). The ledger's folded style still masks that last shape, so stored statement
    descriptions and payment matching read as before.
- **What was read** says so under the fields: long numbers keep only their last four digits, shown as `••••`.
- Logs carry ids, the outcome and counts only, never what a document says or its file name.

### What is sent to the Claude API

For each document that is not a personal ID: the file itself (PDF, or a PNG or JPEG image up to 5 MB; other types
are not sent and come back as "Couldn't read"), the type it was filed as, and the fixed instructions and schema.
Nothing else: no entity names, no other documents, no account data. Each document costs two calls (the classifier,
then the reader for its kind; a receipt's second call is the receipt reader's).

### Setup

The key is the same one receipts use, kept outside the repo (see docs/receipt-reading.md):

```
cd src/CoinOp.Intake.Worker
dotnet user-secrets set "Anthropic:ApiKey" "<your key>"
```

or the `ANTHROPIC_API_KEY` environment variable. Settings, under `CoinOp:DocumentIntake` in the worker:

| Setting  | Default                              | Meaning                                                                     |
|----------|--------------------------------------|-----------------------------------------------------------------------------|
| `Reader` | `Claude`                             | `Claude` (the API when a key is set; without one nothing is read), `Sample` |
| `Model`  | the receipt model (`CoinOp:Receipts:Model`, `claude-opus-5-5`) | the model for both steps                          |

Without a key every document comes back as "Couldn't read" with "Automatic reading is not set up (no Claude API
key). Fill in the details by hand." Previews and the Playwright tests (`COINOP_SAMPLE_DATA=1`) use the **sample
reader**: made-up fields, never a call to any outside service. It takes the kind from the file name
(`contract`, `agreement`, `w9`, `coi`, `insurance`, `invoice`, `receipt`, `statement`, `passport`, `drivers`),
else from a line `COINOP-KIND: <kind>` in the file, else from the type it was filed as; a name containing
`unreadable` reads nothing. A line `COINOP-TITLE: <text>` gives an Other document's title as if it were read from the
page, and is masked like any value read (the e2e tests use it with made-up numbers). Tests never call the Claude API.

## Personal IDs

Personal ID documents are never sent to the Claude API. The API does not publish `IntakeRequested` for them (new
upload, new version or Read again), their read link serves nothing, and the worker refuses one anyway if it ever
arrived. Only the file and the expiry date you type in are kept.
