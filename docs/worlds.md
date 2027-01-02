# Worlds (Clients)

Worlds are the clients of one player (entity), normally the business, and their contracts. They live in the Clients
module, in its own Marten schema `clients`, events included. Use made-up names in tests and samples ("Sample Client");
real client names belong only in your own data.

## A client

- Name (up to 120 characters), optional contact notes (up to 2,000 characters).
- Payer names: the names the bank shows on this client's deposits (up to 20), used to match payments (#40, below). They are
  trimmed and kept once each, ignoring case. A payer name belongs to one client of the player, so a deposit can never match
  two; another player may use the same one.
- The list shows how many of its contracts are active and how many are drafts.
- A client with contracts can't be deleted (409): end its contracts instead. Delete is for one added by mistake.
- Adding and editing a client take a per-entity lock (a transaction-scoped Postgres advisory lock) before the payer names
  are checked against the player's other clients, and hold it until the save commits. So two saves at the same moment are
  checked one after the other, and only one of them can get a payer name (the other gets 400).

## A contract: an event stream

Each contract is its own stream:

| Event | Carries |
| --- | --- |
| `ContractDrafted` | client, entity, title, start date, optional end date, billing terms |
| `ContractSigned` | the day it was signed |
| `RateChanged` | the day the new terms take effect, the new terms |
| `ContractRenewed` | the new end date, optional new terms (from the day after the old end date) |
| `ContractEnded` | the day it ended, the reason |

A contract can also be drafted from a document confirmed in Inventory's review queue (#50): Worlds consumes
`ContractDocumentConfirmed` and starts the stream with `ContractDrafted`, under the client the owner picked (only one of
that player's) or, failing that, the client of that name, or a new client. It is always a **Draft**, never signed. The
event carries its own contract id, so a redelivery finds the stream and adds nothing. Terms Worlds would refuse are
logged (ids only) and dropped.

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

## Payment matching (#40)

The ledger publishes `TransactionRecorded` (CoinOp.Contracts/Ledger: tenant, entity, account, transaction id, date, amount
in cents, the masked description) through the outbox for every transaction it records: each new row of a CSV or OFX import,
and each row approved from a PDF statement. A row already imported is not recorded or published again. When a transaction is
moved to another entity, it publishes `TransactionMovedToEntity` (tenant, transaction, from and to entity). Both go to one
sequential local queue (`client-deposits`).

Clients keeps its own copy of each deposit (money in only; money out is ignored) in its own schema, and never reads the
ledger. A redelivered `TransactionRecorded` finds the copy and changes nothing.

The deposits recorded before the ledger published `TransactionRecorded` never reached Clients, so a one-time backfill
publishes them: about 30 seconds after start-up, for each account (tenant) with money in the ledger that has not had it,
the ledger publishes `TransactionRecorded` again for every money-in transaction it holds, under the entity it is under now
(one moved since it was imported goes to its new entity), through the outbox. A `RecordedTransactionsBackfill` document in
the `ledger` schema, saved in the same transaction, marks the account done, so it runs once; if it fails, nothing is marked
and the next start-up tries again. Deposits Clients already has are redeliveries and change nothing, so running it again
is harmless. The tests turn the start-up run off (`CoinOp:Ledger:TransactionBackfill` set to `false`) and run
`RecordedTransactionsBackfillSweep` themselves. After it has run, Match payments' Reload shows the older deposits too. A moved deposit follows its new entity, its
rejections are cleared, and a match made for the old entity is undone (money never pays across entities).

Suggestions are worked out when the list is asked for (`PaymentMatching` in src/Modules/CoinOp.Clients/PaymentMatching.cs),
so they follow new contracts, terms and payer names. A deposit is suggested for an open expected payment (expected or
overdue) only under the same entity, posted from 10 days before its due date to 30 days after, not rejected for it, and with
at least one of:

| Sign | Points |
| --- | --- |
| The exact amount still expected | 50 |
| An hourly estimate within 10% (flagged "check amount") | 25 |
| One of the client's payer names in the description (ignoring case and spacing) | 30 |
| The payment's invoice number in the description (also as the ledger masks a long number) | 40 |
| The date: on the due date 20, within 3 days 15, otherwise 5 | |

Each deposit keeps its best three, highest score first. Nothing is ever matched without the owner.

- Confirm: the deposit pays the payment in full. It becomes `Received` (with the day the deposit posted), and
  `PaymentReceived` (CoinOp.Contracts/Clients: tenant, entity, client, contract, expected payment, transaction, amount in
  cents, received-on, partial) goes on the contract's stream and out through the outbox in the same transaction.
- Part: the deposit pays part of it (it must be less than what is still expected); the rest stays expected, and another
  deposit can pay it. A deposit pays one expected payment at most; a received or waived one takes no more.
- Unmatch: the payment is expected again (less any other part received), the deposit can be matched again, and
  `PaymentUnmatched` is recorded on the contract's stream and published.
- Reject: the deposit is never suggested for that payment again (it can still be matched by hand).
- A payment that has received anything is settled: new terms never change or remove it.

Matches are made one at a time per contract and per deposit (advisory locks), so two at once can't both use one deposit.

## Progress and the renewal calendar (#41)

Worked out when asked, from the contracts and their expected payments (`ContractProgress` in
src/Modules/CoinOp.Clients/ContractProgress.cs); nothing is stored. Every figure is one player's: a client and its
contracts belong to one entity, and nothing is added up across players.

- Per signed contract (a draft expects nothing):
  - To date: the payments due on or before today (waived ones left out, an invoiced amount where set) against what has
    been received towards them. Marked as an estimate when an hourly estimate is in it; hourly payments without expected
    hours are counted as not estimated.
  - The term: every payment the terms say to expect up to the end date (or the day it ended), the saved ones as they
    stand, against everything received on the contract. Unknown for an open-ended retainer or hourly contract, or when an
    hourly payment has no amount to expect; an open-ended milestone contract has its milestones' total.
  - Overdue payments (expected and past their due date), oldest first, with what is past due on each and how many days
    late. The page says "3 overdue, $7,500.00 past due".
- Per client: the same to-date figures, what has been received and the overdue payments, across its signed contracts.
- The renewal calendar: from today to 12 months ahead, by date, each active contract's end date (renew it or let it end)
  and each milestone payment due and not received yet, with its client. Before them, each active contract whose end date
  has already passed, however long ago (never renewed or ended), as `ContractLapsed`: dated on its end date, with negative
  days left. The page shows them first, "ended N days ago", to renew or end.
- Home's "Needs you this week" lists each overdue expected payment (with what is past due on it), each active contract
  past its end date ("ended N days ago, renew or end it"), and each contract that
  ends in the next 7 days, labelled with its player, from these two routes.

## The Worlds page

The client list, add and edit a client, and a client's contracts: draft, sign, new terms, renew and end. Each step opens a
panel that asks first (Yes or No), with its date and, where it applies, the terms. A contract's history shows as a
timeline. Payments opens a contract's expected payments: due date, what each is for, amount (an estimate is marked),
status pill, and for one not settled, set the invoiced amount or waive it (both ask first). An open payment can be matched
to a chosen deposit by hand (in full or as part), and each deposit received against a payment can be unmatched (both ask
first). Match payments opens the suggestions: each deposit, the expected payments it may be with the score and why, and
Confirm, Part and Reject (each asks first); Reload fetches deposits imported since, and a match or unmatch by hand
from the payments table reloads it too. Renewing with new terms says the day they start: the day after the old end date. An open client shows its income received against expected (#41): a bar
for all its contracts to date, and for each signed contract one to date and one for the term, with its overdue payments
highlighted (they are highlighted in the expected payments table too). Renewal calendar opens the player's contract ends
and milestones for the next 12 months, by month. An open client also lists its requirements (#42), with Add, Edit, Renewed
and Delete (delete asks first), each showing how long is left and "On Levels" once its date was sent as a deadline. With
arcade mode off the page is "Clients".

## Requirements and Levels (#42)

A client's requirements are the documents it asks the owner for, each with a type (`CertificateOfInsurance`, `BankProof`,
`WorkersCompForm`, `W9` or `Other`), a name (the type's name unless given; required for `Other`, up to 80 characters), a
renew-by date, how often it repeats (`None`, `Monthly`, `Quarterly`, `Yearly`) and optional notes. It may name the Inventory
document that answers it, by id only: Clients never reads the documents schema, and the page fills the choice from the
Inventory list (ID documents left out). A client keeps up to 50; they are deleted with the client.

Renewed moves a recurring requirement one period on (on its anchor day, the day of the month it was set for, or the last
day of a shorter month: one anchored on the 31st goes Jan 31, Feb 28, Mar 31), or to the date given, which must be after the current one; a one-off needs the date. It can link the new document at the same
time. The response carries `anchorDay`, so the page prefills the renew form with the same date the API would pick. Its status is `Current`, `DueSoon` (within 30 days, today included) or `Overdue`, worked out, never stored.

The deadline sweep (every 6 hours; `CoinOp:Clients:DeadlineCheck` set to `false` turns the timer off, as the tests do)
publishes through the outbox:

- `ContractRenewalDue` (CoinOp.Contracts/Clients: tenant, entity, client, contract, client name, contract title, end date)
  once per end date, for an active contract ending within 30 days (`ClientDeadlineRules.NoticeDays`). A renewal's new end
  date is a new notice when that one comes near. A `ContractRenewalNotice` in the `clients` schema remembers each one sent.
- `ClientRequirementDue` (tenant, entity, client, requirement, client name, type, name, due date, linked document id) once
  per renew-by date, from 30 days before it, and also when the date has already passed (a requirement added late is still
  owed). A new date (renewed, or edited) is a new notice.

Levels' **Check now** runs the same check at once (`CheckClientDeadlines`, request/reply) and the Deadlines module turns
each notice into a deadline, once per source and date (see docs/levels.md). Clients does not know who listens: the
architecture tests forbid any reference to the Deadlines module or its contracts. A deadline already made stays on Levels
when the requirement is renewed, edited or deleted: the owner closes it there.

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
| `GET /api/clients/payment-matches/suggestions?entityId=` (unmatched deposits with their best suggestions) | `ListPaymentSuggestions` |
| `GET /api/clients/deposits?entityId=` (unmatched deposits, newest first) | `ListUnmatchedDeposits` |
| `POST /api/clients/expected-payments/{id}/match?entityId=` (transaction id, partial; 409 if the deposit is taken or the payment received or waived) | `MatchExpectedPayment` |
| `DELETE /api/clients/payment-matches/{transactionId}?entityId=` | `UnmatchPayment` |
| `POST /api/clients/payment-matches/reject?entityId=` (transaction id, expected payment id) | `RejectPaymentSuggestion` |
| `GET /api/clients/progress?entityId=&clientId=` (each client's received against expected; client optional) | `ListClientProgress` |
| `GET /api/clients/calendar?entityId=` (contract ends and open milestones, the next 12 months; lapsed contracts first) | `GetRenewalCalendar` |
| `GET /api/clients/{clientId}/requirements?entityId=` (by renew-by date) | `ListClientRequirements` |
| `POST /api/clients/{clientId}/requirements?entityId=` | `AddClientRequirement` |
| `PUT /api/clients/requirements/{id}?entityId=` | `UpdateClientRequirement` |
| `POST /api/clients/requirements/{id}/renew?entityId=` (next renew-by date optional for a recurring one; document optional) | `RenewClientRequirement` |
| `DELETE /api/clients/requirements/{id}?entityId=` | `DeleteClientRequirement` |

The Clients module never reads another module's data: the architecture tests forbid references to other modules (and
to Npgsql or Weasel directly), and an integration test captures every SQL statement the Clients store sends and checks
that each one stays in the `clients` schema.
