# Reading receipts with the Claude API (#19)

Every receipt that arrives (uploaded in the browser, or picked up from Gmail) is read by the intake worker
(`src/CoinOp.Intake.Worker`). The worker finds the merchant, the purchase date and the total, and sends them back
to the API. The receipt then waits on the receipts page under **To review** until you confirm or correct the
figures. Nothing is booked from a receipt automatically.

## How it works

1. The API stores the file and publishes `ReceiptReceived` over RabbitMQ (queue `coinop.intake.receipts`). The
   message carries a **read link**: a URL to that one file that runs out after an hour (ASP.NET Data Protection,
   time limited). The worker has no access to the file store or the database.
2. The worker fetches the file through the link and sends it to the Claude API (model `claude-opus-5-5`, structured
   outputs, so the reply always has the same JSON shape: merchant, date, total in cents, currency, confidence and
   a note).
3. Every text field is **masked** before it is logged, stored or sent: in any run of more than four digits, all but
   the last four become `•` (`AccountNumbers.Mask` in `CoinOp.Contracts`). The API masks again before storing.
4. The worker publishes `ReceiptRead` on `coinop.intake.results`. The receipt becomes **needs review** or, when
   nothing could be read, **enter by hand**.
5. On the receipts page you check the figures, correct them and confirm (`POST /api/documents/receipts/{id}/confirm`).
   **Read again** sends a receipt back to the worker with a fresh link (for example after you set up the key).

The worker only logs receipt ids and outcomes, never what a receipt says.

## Setting up the API key

The key is never committed. Without one the worker does not fail: every receipt is marked **enter by hand**.

Create an API key in the Claude Console (https://platform.claude.com), then give it to the worker in either way:

- **User secrets** (recommended on your own machine; kept in your user profile, outside the repo):

  ```
  dotnet user-secrets set "Anthropic:ApiKey" "<your key>" --project src/CoinOp.Intake.Worker
  ```

- **Environment variable** `ANTHROPIC_API_KEY` for the worker process (for a server or CI secret store).

Restart the AppHost after setting it. To remove it: `dotnet user-secrets remove "Anthropic:ApiKey" --project src/CoinOp.Intake.Worker`.

Notes:

- Receipt images, PDFs and email bodies are sent to the Claude API to be read, and API usage is billed to the
  Console organization the key belongs to.
- HEIC photos cannot be read by the API yet, and photos over 5 MB are not sent: those are left for manual entry.
- The request uses server-side refusal fallbacks (`fallbacks: "default"`), so a refusal in a category with a
  recommended fallback model is answered by that model in the same call. A refusal or a request the API turns down
  leaves the receipt for manual entry. The API being busy or not reached (429, 5xx, the network, a timeout) is tried
  again a few times first, then the receipt is left for manual entry with the reason (#52, docs/document-intake.md).

## Settings (`CoinOp:Receipts` in the worker's configuration)

| Setting      | Default            | Meaning                                                                    |
|--------------|--------------------|----------------------------------------------------------------------------|
| `Reader`     | `Claude`           | `Claude` (Claude API when a key is set, else manual entry) or `Sample`.    |
| `Model`      | `claude-opus-5-5`  | The Claude model used for reading.                                         |
| `ApiBaseUrl` | `https+http://api` | Where the read links point; resolved through Aspire service discovery.     |

Previews and the Playwright tests (`COINOP_SAMPLE_DATA=1`) use the `Sample` reader: made-up figures, never a call
to the Claude API. Unit and integration tests use fakes.
