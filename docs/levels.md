# Levels (Deadlines)

Levels are the deadlines of one player (entity): filings, renewals, client requirements and tasks. They live in the
Deadlines module, in its own Marten schema `deadlines`.

## A deadline

- Title (up to 120 characters), kind (`Filing`, `Renewal`, `ClientRequirement`, `Task`), due date, optional notes
  (up to 2,000 characters).
- Recurrence: `None`, `Monthly`, `Quarterly` or `Yearly`.
- Status: `Open`, `Done` or `Skipped`, with the day it was closed (`completedOn`).
- `sourceModule` and `sourceId` name the module and record that made it, for deadlines created from other modules'
  events (#33). Deadlines added by hand leave them empty.
- `daysLeft` is worked out from the API clock: whole days to the due date, negative when overdue, empty once closed.

## Recurrence

Marking a repeating deadline done, or skipping it, closes it and adds the next occurrence in the same save: one month,
three months or a year after its due date. The day of the month is kept, and a shorter month uses its last day: a
deadline due Jan 31 monthly is next due Feb 28 (Feb 29 in a leap year), then Mar 31. The next occurrence keeps the
title, kind, notes, recurrence and source, and points back to the one it follows (`previousId`).

Only open deadlines can be edited, done or skipped (409 otherwise). Closing the same deadline twice at once is also 409,
so it never makes two next occurrences.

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

Open deadlines are listed soonest first; done and skipped ones latest first.
