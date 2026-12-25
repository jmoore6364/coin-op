# Ledger export for the accountant (#22)

The Coins page has an export panel for the selected player. It downloads a CSV of that player's ledger for one
month, or for a date range (both days included, two years at most).

`GET /api/ledger/export?entityId=...&month=yyyy-MM` or `...&from=yyyy-MM-dd&to=yyyy-MM-dd`

## What is in it

One entity only. Money never mixes between entities: the export holds only rows under the entity asked for,
and a transfer between a business and Personal shows only that entity's side.

| Column | What it holds |
| --- | --- |
| Date | The day posted (transactions) or the day of the transfer, `yyyy-MM-dd` |
| Account | The account's own name and the last four digits of its number, such as `Sample Card x4242`. Empty for transfers |
| Description | The statement description, or the transfer's note. Longer digit runs are masked |
| Category | The category. A split transaction gives one row per split line. Empty when uncategorized |
| Amount | Dollars with two decimals, minus for money out, no currency sign |
| Receipt matched | `yes` or `no` for a transaction; empty for a transfer |
| Transfer type | Owner contribution, Owner distribution, Reimbursement or Mileage. A personal-card charge a business owes back shows Reimbursement |

The file is UTF-8 with a byte order mark, RFC 4180 quoting and CRLF line ends. Text that a spreadsheet would read
as a formula gets a leading apostrophe.

## Changing the format

The accountant's own format is not settled yet. The columns are defined in one place,
`LedgerExport.Columns` in `src/Modules/CoinOp.Ledger/Export/LedgerExport.cs`: add, drop, rename or reorder them
there. The rows come from `LedgerExport.Rows`, which reads the transaction list and transfer projections.
