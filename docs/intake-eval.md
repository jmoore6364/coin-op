# Extraction evaluation set (Phase 4, #51)

A small set of sample documents, kept **outside git**, that checks how well the intake worker classifies and reads
documents. Run it before and after every change to a prompt, a schema or the model, and compare the scores.

The tool is `tools/CoinOp.Intake.Eval`. It runs the worker's own code: the real Claude classifier and readers
(`ClaudeDocumentReader`, with `ClaudeReceiptReader` for receipts) and then the worker's checks and masking
(`IntakeRequestedHandler.Answer`), so what is scored is exactly what the worker would send back to the API. The file
comes from disk instead of a read link; nothing is sent to the API host, RabbitMQ or a database.

It never runs as part of `dotnet test` and never by itself: each run calls the Claude API (about two calls per sample)
and is billed to the key's Console organization. The unit tests (`tests/CoinOp.Intake.Eval.Tests`) use a fake reader.

## The folder

`%LOCALAPPDATA%\CoinOp\eval` (for example `C:\Users\<you>\AppData\Local\CoinOp\eval`), or another folder given with
`--folder <path>` or the `COINOP_INTAKE_EVAL_DIR` environment variable. It is outside the repo, so nothing in it can be
committed.

Every folder under it, at any depth, that holds an `expected.json` is one sample. Beside `expected.json` goes exactly one
document file: `.pdf`, `.png`, `.jpg`/`.jpeg` or `.txt` (the worker sends PDFs and images up to 5 MB to the API).

```
%LOCALAPPDATA%\CoinOp\eval\
  sample-contract-retainer\
    sample-contract-retainer.pdf
    expected.json
  sample-w9\ ...
  mine\
    office-lease\
      lease.pdf
      expected.json
```

## Seeding the made-up samples

```
dotnet run --project tools/CoinOp.Intake.Eval -- seed
```

This writes nine one-page text PDFs, each with its `expected.json`, into folders whose names start with `sample-`:
a retainer contract, an hourly statement of work, a W-9 (with a made-up, already masked tax ID, `XX-XXX4321`), a
certificate of insurance, an invoice, a receipt, a business license (Other), a bank statement, and a made-up
identification card marked SPECIMEN, filed as Other, which checks that the classifier stops at "looks like a government
ID" and that nothing read from it is kept. Every name, number and date is invented (Acme LLC, Sample Client Inc.,
Sample Insurance Co, Sample Bank); nothing comes from `business/` or any real document. The samples are written by code
(`tools/CoinOp.Intake.Eval/SampleSet.cs`), so they are the same on every machine.

Seeding again rewrites only the `sample-*` folders. Folders you added yourself are never touched.

## Adding your own documents

Real documents make the set much more useful, and they stay on your machine:

1. Make a folder for each document outside the `sample-*` ones, for example `eval\mine\office-lease\`.
2. Copy the document in (one file per folder).
3. Write `expected.json` beside it with what a careful person would read from it.

Never put a personal ID (driver's license, passport, state or other government ID) in the folder: personal IDs are never
sent to the Claude API. A sample whose `declaredType` is a personal ID type (`Passport`, `DriversLicense`, `StateId`,
`GovernmentId`) is skipped and never sent, as the app skips it.

Never copy a document, or its `expected.json`, into the repo. The eval folder and `business/` are the only places for
them.

### expected.json

```json
{
  "kind": "Contract",
  "declaredType": "Contract",
  "fields": {
    "clientName": { "anyOf": ["Sample Client Inc.", "Sample Client"] },
    "title": { "contains": "consulting" },
    "startDate": "2026-03-01",
    "endDate": "2028-02-28",
    "noticeTerms": { "contains": "60 days" },
    "billingKind": "Retainer",
    "amountCents": 450000,
    "dueDay": 1,
    "hourlyRateCents": null
  }
}
```

- `kind` (required): what the classifier should name: `Contract`, `W9`, `CertificateOfInsurance`, `Invoice`,
  `Receipt`, `BankStatement`, `GovernmentId` or `Other`.
- `declaredType` (optional): the Inventory type it would be filed as (`Contract`, `W9`, `CertificateOfInsurance`,
  `License`, `Agreement`, `Other`, ...). The worker is given it as a hint, as in the app.
- `fields` (optional): the fields to check, by the names in `docs/document-intake.md` (the kind's fields in
  `src/CoinOp.Intake.Worker/Documents/DocumentFields.cs`). Fields not listed are not scored. Each value is:
  - a string or a whole number: the value read must be the same, ignoring case, spacing and a trailing full stop
    (dates `YYYY-MM-DD`, amounts in cents, choices such as `Retainer` or `LimitedLiabilityCompany`);
  - `null`: nothing may be read (the document does not say, or a rule drops it, such as hourly fields on a retainer);
  - `{ "contains": "..." }`: the value read contains the text (for long text such as renewal and notice terms);
  - `{ "anyOf": ["...", "..."] }`: any one of the values.

Values are compared after the worker's checks and masking, so write what the worker should send back: a W-9's
`tinLastFour` is the last four digits only, and any number longer than four digits in a text field comes back masked
(`••••1234`).

A `GovernmentId` sample counts as right only when reading stopped there and nothing at all was kept (no fields, no
deadlines).

## Running it

The key is the worker's: `Anthropic:ApiKey` in the worker's user secrets (the tool shares them) or the
`ANTHROPIC_API_KEY` environment variable. See docs/receipt-reading.md.

```
dotnet run --project tools/CoinOp.Intake.Eval -- run
```

Options:

| Option            | Meaning                                                                                  |
|-------------------|------------------------------------------------------------------------------------------|
| `--folder <path>` | The eval folder, instead of `%LOCALAPPDATA%\CoinOp\eval` or `COINOP_INTAKE_EVAL_DIR`.    |
| `--threshold <n>` | The overall score to pass, 0 to 1 (default 0.8).                                         |
| `--model <model>` | The model, instead of `CoinOp:DocumentIntake:Model`, `CoinOp:Receipts:Model` or the worker's default (`claude-opus-5-5`). |
| `--only <text>`   | Only the samples whose folder name contains the text.                                    |
| `--show-values`   | Also print, for each miss, what was expected and what was read, and the reader's note.   |

The tool reads the model from the same places it reads the key (the worker's user secrets and environment variables,
e.g. `CoinOp__DocumentIntake__Model`). If the worker gets its model from anywhere else (an appsettings file or the
AppHost), pass the same model with `--model`, so the run scores the model the worker actually uses.

Without a key it reads nothing and stops with "The evaluation needs a Claude API key ..." (exit code 2).

It prints each sample's score and misses, then accuracy per kind (the classification, then each field), then the
overall score: one check for each sample's kind plus one per expected field, over all samples. By default only field
names, counts and scores are printed; `--show-values` prints values too, on your own screen only (do not paste them
anywhere).

| Exit code | Meaning                                                                             |
|-----------|-------------------------------------------------------------------------------------|
| 0         | At or above the threshold.                                                          |
| 1         | Below the threshold, nothing scored, or a sample could not be run (see ERROR).       |
| 2         | Could not run: no key, no samples, or bad arguments.                                |

## Before changing a prompt

1. Run the set on the current code and note the overall score and the per-kind lines.
2. Change the prompt, schema or model (`ClaudeDocumentReader`, `DocumentFields`, `ClaudeReceiptReader`).
3. Run it again. Keep the change only if no kind got worse; look at `--show-values` for the fields that did.
4. If a real document exposed the problem, keep it (and its `expected.json`) in your eval folder so it is checked
   every time from now on.
