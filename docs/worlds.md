# Worlds (Clients)

Worlds are the clients of one player (entity), normally the business, and their contracts. They live in the Clients
module, in its own Marten schema `clients`, events included. Use made-up names in tests and samples ("Sample Client");
real client names belong only in your own data.

## A client

- Name (up to 120 characters), optional contact notes (up to 2,000 characters).
- Payer names: the names the bank shows on this client's deposits (up to 20), used to match payments (#40). They are
  trimmed and kept once each, ignoring case. A payer name belongs to one client of the player, so a deposit can never match
  two; another player may use the same one.
- The list shows how many of its contracts are active and how many are drafts.
- A client with contracts can't be deleted (409): end its contracts instead. Delete is for one added by mistake.

## A contract: an event stream

Each contract is its own stream:

| Event | Carries |
| --- | --- |
| `ContractDrafted` | client, entity, title, start date, optional end date, billing terms |
| `ContractSigned` | the day it was signed |
| `RateChanged` | the day the new terms take effect, the new terms |
| `ContractRenewed` | the new end date, optional new terms (from the day after the old end date) |
| `ContractEnded` | the day it ended, the reason |

An inline projection keeps the `Contract` read model in the same transaction: status (`Draft`, `Active`, `Ended`), the
latest terms, every period of terms with the day it starts (`rates`), and the history, oldest first.

The rules (anything else is 409 Conflict; bad input is a validation problem, 400):

- Sign: only a draft. It becomes active.
- New terms: a draft or an active contract. They start on or after the start date, on or after the latest terms' date
  (the same day replaces them) and not after the end date (renew first).
- Renew: only an active contract with an end date (an open-ended one has nothing to renew). The new end date is after
  the current one.
- End: a draft (never signed) or an active contract, once, with a reason. An active one ends on or after the day it was
  signed.
- Ended is final.

The rules are in `ContractRules` (src/Modules/CoinOp.Clients/Contract.cs). Two changes to one contract at once: the
second gets 409.

## Billing terms

One record for all three kinds, told apart by `kind`; only that kind's fields are kept. Amounts are whole cents.

- `Retainer`: `amountCents` every `Monthly` or `Quarterly` period, due on `dueDay` (1 to 31; the last day in a shorter month).
- `Hourly`: `hourlyRateCents`, invoiced `Monthly` or `BiWeekly`, with optional `expectedHours` per period.
- `Milestone`: `milestones`, each with a name, `amountCents` and due date (1 to 50, kept by due date).

`periodEstimateCents` is what one period of the latest terms is expected to bring: a retainer's amount, or an hourly rate
times the expected hours. It is empty for hourly terms without expected hours and for milestones. It is a plain figure from
the terms, not a forecast.

## Expected payments (#39)

From an active contract's terms the Clients module makes the payments to expect, each period of terms on its own (new
terms apply from their effective date):

- Retainer: one each month (or quarter) on the due day, the last day of a shorter month. The first is the first due day on
  or after the day the terms start; quarterly ones follow every three months from it.
- Hourly: one per invoice period (calendar months, or two weeks counted from the day the terms start), due on the period's
  last day. The amount is an estimate, the rate times the expected hours (zero without expected hours), until you set the
  invoiced amount and, optionally, the invoice number. The estimate is for a full period, even for a period cut short by
  new terms or the end date.
- Milestone: one per milestone, on its due date.

Retainer and hourly payments are made for every period since the start and up to three months ahead of today
(`ExpectedPaymentRules.HorizonMonths`); milestones are all made. Nothing is due after the end date or the day the contract
ended; a renewal moves the end date on, so more follow. A contract that was never signed has none, even once ended.

They are made again after every sign, new terms, renewal and end, and by a daily sweep (so the three months roll on; set
`CoinOp:Clients:ExpectedPaymentCheck` to `false` to turn the timer off, as the tests do). Each id is stable for the contract
and its period or milestone, so making them again never adds one twice. New terms or an end change or remove the ones that
are not settled; a received, waived or invoiced one is never changed or removed. If making them fails right after a
change (the change itself is saved), it is logged and queued on the durable local queue to try again.

Each new one is published once as `PaymentExpected` (CoinOp.Contracts/Clients: tenant, entity, client, contract, expected
payment id, due date, amount in cents, whether it is an estimate). When new terms give an unsettled one a new date or
amount, `PaymentExpectationChanged` (the same fields and id) is published; when one is removed (new terms no longer have
it, or the contract ended), `PaymentExpectationWithdrawn` (tenant, entity, client, contract, expected payment id). Its status is `Expected`, `Overdue` (expected and past its
due date, worked out, never stored), `Waived` or `Received` (matching, #40).

## The Worlds page

The client list, add and edit a client, and a client's contracts: draft, sign, new terms, renew and end. Each step opens a
panel that asks first (Yes or No), with its date and, where it applies, the terms. A contract's history shows as a
timeline. Payments opens a contract's expected payments: due date, what each is for, amount (an estimate is marked),
status pill, and for one not settled, set the invoiced amount or waive it (both ask first). With arcade mode off the page
is "Clients".

## API

Every route names the player with `entityId`: a player not on the account is 403, a client or contract of another player
or an unknown id is 404.

| Route | Name |
| --- | --- |
| `GET /api/clients?entityId=` | `ListClients` |
| `GET /api/clients/{id}?entityId=` | `GetClient` |
| `POST /api/clients?entityId=` | `CreateClient` |
| `PUT /api/clients/{id}?entityId=` | `UpdateClient` |
| `DELETE /api/clients/{id}?entityId=` | `DeleteClient` |
| `GET /api/clients/{clientId}/contracts?entityId=` (drafts and active first, then ended) | `ListClientContracts` |
| `POST /api/clients/{clientId}/contracts?entityId=` | `DraftContract` |
| `GET /api/clients/contracts/{id}?entityId=` | `GetContract` |
| `POST /api/clients/contracts/{id}/sign?entityId=` | `SignContract` |
| `POST /api/clients/contracts/{id}/rate?entityId=` | `ChangeContractRate` |
| `POST /api/clients/contracts/{id}/renew?entityId=` | `RenewContract` |
| `POST /api/clients/contracts/{id}/end?entityId=` | `EndContract` |
| `GET /api/clients/expected-payments?entityId=&contractId=&status=` (by due date; contract and status optional) | `ListExpectedPayments` |
| `POST /api/clients/expected-payments/{id}/invoice?entityId=` (amount in cents, optional invoice number; 409 if received or waived) | `SetExpectedPaymentInvoice` |
| `POST /api/clients/expected-payments/{id}/waive?entityId=` (409 if received or waived) | `WaiveExpectedPayment` |

The Clients module never reads another module's data: the architecture tests forbid references to other modules (and
to Npgsql or Weasel directly), and an integration test captures every SQL statement the Clients store sends and checks
that each one stays in the `clients` schema.
