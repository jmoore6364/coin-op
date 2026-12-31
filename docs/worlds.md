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

## The Worlds page

The client list, add and edit a client, and a client's contracts: draft, sign, new terms, renew and end. Each step opens a
panel that asks first (Yes or No), with its date and, where it applies, the terms. A contract's history shows as a
timeline. With arcade mode off the page is "Clients".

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

The Clients module never reads another module's data: the architecture tests forbid references to other modules (and
to Npgsql or Weasel directly), and an integration test captures every SQL statement the Clients store sends and checks
that each one stays in the `clients` schema.
