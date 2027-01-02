# Levels (Deadlines)

Levels are the deadlines of one player (entity): filings, renewals, client requirements and tasks. They live in the
Deadlines module, in its own Marten schema `deadlines`.

## A deadline

- Title (up to 120 characters), kind (`Filing`, `Renewal`, `ClientRequirement`, `Task`), due date, optional notes
  (up to 2,000 characters).
- Recurrence: `None`, `Monthly`, `Quarterly` or `Yearly`.
- Status: `Open`, `Done` or `Skipped`, with the day it was closed (`completedOn`).
- `sourceModule` and `sourceId` name the module and record that made it, for deadlines created from other modules'
  events (see below). Deadlines added by hand leave them empty.
- `daysLeft` is worked out from the API clock: whole days to the due date, negative when overdue, empty once closed.

## Recurrence

Marking a repeating deadline done, or skipping it, closes it and adds the next occurrence in the same save: one month,
three months or a year after its due date. The day of the month is kept, and a shorter month uses its last day: a
deadline due Jan 31 monthly is next due Feb 28 (Feb 29 in a leap year), then Mar 31. The next occurrence keeps the
title, kind, notes, recurrence and source, and points back to the one it follows (`previousId`).

Only open deadlines can be edited, done or skipped (409 otherwise). Closing the same deadline twice at once is also 409,
so it never makes two next occurrences.

## Reminders

Reminders are in the app only: nothing is emailed. An open deadline is in its reminder window from 14 days before its
due date (`reminder` is `14`) and in the last one from 3 days before, down to the due day (`reminder` is `3`). Further
off, overdue or closed, `reminder` is empty. The Levels page shows the 14-day one as a quiet badge and the 3-day one as a
red one.

A sweep (every 6 hours, starting a minute after the API starts) publishes `DeadlineReminder` (CoinOp.Contracts.Deadlines)
once per deadline per window. A deadline first met inside 3 days gets only the 3-day one. A new due date starts over.
Turn the timer off with `CoinOp:Deadlines:ReminderCheck=false` (the integration tests do, and run the sweep themselves).

## On-time streak

Per player: how many deadlines in a row, most recent first, were done on or before their due date. A late completion,
or an open deadline whose due date passes, resets it to 0. Skipped deadlines neither count nor reset it. A missed
deadline counts from the start of the day after its due date, so one done on time later that day still counts; done
ones on the same day go by the time they were done.

## Boss level

The year's biggest deadline. The player can mark one deadline per calendar year (of its due date) as the Boss; marking
another one of that year moves the mark. Only an open deadline can be marked; a Boss that is done stays the Boss of its
year, shown as beaten. With nothing marked, the Boss is the soonest open `Filing` due this year. When this year has
neither (the last days of December), next year's is used. The mark is not carried to a recurring deadline's next
occurrence. The page shows a Boss card with a live countdown to the end of the due day: days, and hours under 2 days.

## From Inventory, Lives and Worlds

Deadlines are also made from other modules' events (#33), which the Deadlines module gets through `CoinOp.Contracts` and
Wolverine only. It never reads another module's data or schema: the architecture tests forbid any reference to the
Documents, Subscriptions or Clients modules (or to Npgsql directly), and an integration test captures every SQL statement the
Deadlines store sends and checks that each one stays in the `deadlines` schema.

- `DocumentExpiring` (Inventory, #29) becomes `Renew <document title>`, due on the expiry date.
- `DocumentDeadlineConfirmed` (Inventory's review queue, #50) becomes the deadline the owner kept and confirmed, with its
  title, date and kind (`Renewal` or `Task`) as confirmed and the reader's reason as notes. It shares the document's key,
  so a confirmed deadline and the document's own expiry notice on the same day make one deadline.
- `RenewalDue` (Lives) becomes `<vendor> renews`, due on the bill date. A drained one gets a note to keep or cancel it.
- `ContractRenewalDue` (Worlds, #42) becomes `Renew <client>: <contract title>`, a `Renewal` due on the contract's end date.
- `ClientRequirementDue` (Worlds, #42) becomes `<document> for <client>` (such as "Certificate of insurance for Sample
  Client"), a `ClientRequirement` due on its renew-by date.

They are deadlines that do not repeat, on the entity the event names, with `sourceModule` (`Documents`, `Subscriptions`
or `Clients`) and `sourceId` (the document, subscription, contract or requirement) set. The Levels page labels them
"from Inventory", "from Lives" and "from Worlds" ("from Documents", "from Subscriptions" and "from Clients" with arcade mode
off).

Once per source and date: a `DeadlineSourceNotice` (keyed by module, record and date) is saved with the deadline in the
same transaction. A redelivered event finds it and adds nothing, also after the deadline was done, skipped or deleted; two
deliveries at once make one deadline (the second insert of the notice fails). A new date, such as a renewed certificate
or the next bill, is a new deadline.

The events come from the Inventory expiry sweep, the Lives renewal sweep and the Worlds deadline sweep, which run every 6
hours. **Check now** on the Levels page runs all three checks at once (request/reply: `CheckDocumentExpiries`,
`CheckRenewals` and `CheckClientDeadlines` in Contracts) and adds the deadlines they call for. The checks publish the same events as their sweeps, so other consumers still get them, and
each notice still goes out once per date. A document or subscription that was noticed before #33 shipped gets its deadline
from its next date, or can be added by hand.

## API

Every route names the player with `entityId`: a player not on the account is 403, a deadline of another player or an
unknown id is 404.

| Route | Name |
| --- | --- |
| `GET /api/deadlines?entityId=&status=` (open unless `status` is `Done` or `Skipped`) | `ListDeadlines` |
| `GET /api/deadlines/{id}?entityId=` | `GetDeadline` |
| `POST /api/deadlines?entityId=` | `CreateDeadline` |
| `PUT /api/deadlines/{id}?entityId=` | `UpdateDeadline` |
| `POST /api/deadlines/{id}/complete?entityId=` | `CompleteDeadline` |
| `POST /api/deadlines/{id}/skip?entityId=` | `SkipDeadline` |
| `DELETE /api/deadlines/{id}?entityId=` | `DeleteDeadline` |
| `GET /api/deadlines/summary?entityId=` (streak and Boss) | `GetLevelsSummary` |
| `POST /api/deadlines/{id}/boss?entityId=` | `MarkBossDeadline` |
| `DELETE /api/deadlines/{id}/boss?entityId=` | `UnmarkBossDeadline` |
| `POST /api/deadlines/sources/check?entityId=` (check now: Inventory, Lives and Worlds; the ones added for this player, and a count for the others) | `CheckDeadlineSources` |

Open deadlines are listed soonest first; done and skipped ones latest first.

## Home: needs you this week (#34)

Home has a "Needs you this week" panel for every player at once, each item labelled with its player. It lists what is due in
the next 7 days or overdue:

- open deadlines, the Boss level included (Levels),
- documents that have expired or expire within 7 days (Inventory),
- drained lives and lives renewing within 7 days (Lives), each with its own price,
- receipts waiting in the review queue, one line per player (Tickets),
- documents read and waiting in the document review queue, one line per player (Loot, #50; counted from Inventory's list),
- overdue expected payments, each with what is past due on it, contracts ending within 7 days, and active contracts
  already past their end date (Worlds, #41).

The browser builds the list from each module's existing endpoints, every player and module in parallel, so no module reads
another's data. If one source fails the rest still show, with a short note naming what could not be loaded. Opening an item
selects its player first. Nothing is ever added up across items or players.
