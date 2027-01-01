# Payroll: pay runs and the CSV import

Payroll keeps the pay runs of one player (entity), normally the business, as the payroll provider reported them. Coin-Op
never runs payroll and never moves money: it records what was paid, so the figures sit next to the rest of the books. It
lives in the Payroll module, in its own Marten schema `payroll`. Use made-up labels and figures in tests and samples
("Owner", "Sample Employee").

## A pay run

| Field | What it is |
| --- | --- |
| Pay date | The day the pay was paid. |
| Period start, period end | The pay period it covers (at most a year; the end is not before the start). |
| Employee | A free-text label such as `Owner`. Never an SSN, an ID number, an address or bank details: a label with five or more digits in a row (also with spaces, dashes, dots or slashes between them) is refused. |
| Gross pay | Pay before anything is taken off. Required, more than $0. |
| Taxes withheld | Taxes taken from the employee's pay. |
| Employer taxes | Taxes the employer pays on top of gross pay. |
| Fees | What the payroll provider charged for the run. |
| Other deductions | Other amounts taken from gross pay (benefits, retirement and the like). |
| Net pay | What the employee received. Required. |

Amounts are whole cents and never negative. Each pay run also shows:

- **Expected net**: gross pay minus taxes withheld and other deductions. When net pay is different, the pay run is still
  saved, with a "check net" warning: the export may round, or something else was taken off.
- **Total cost**: gross pay plus employer taxes and fees.

One pay run per pay date, employee label (any case or spacing) and gross pay: a second one is refused (409), and an import
skips it.

Totals are per player only, by the month of the pay date and for the year. There is never a figure across players.

## The CSV import

Export the pay runs from the payroll provider as CSV, one row per employee per pay run, then on the Payroll page choose
**IMPORT CSV**, pick the file and name the columns:

| Mapping field | Required | Read as |
| --- | --- | --- |
| Pay date column | yes | pay date |
| Period start column, period end column | yes | the pay period |
| Employee column | yes | employee label |
| Gross pay column | yes | gross pay |
| Net pay column | yes | net pay |
| Taxes withheld column | no | taxes withheld |
| Employer taxes column | no | employer taxes |
| Fees column | no | fees |
| Other deductions column | no | other deductions |
| Date format | yes | how the dates are written, such as `M/d/yyyy` or `yyyy-MM-dd` |
| Separator | yes | comma, semicolon, tab or pipe |
| Lines to skip before the header | yes | 0 to 50 lines of title text above the header |
| First row is a header | yes | when off, columns are named by number (1, 2, 3...) |

Columns are header names (any case) or 1-based column numbers. An optional column left blank, or a blank cell in it,
counts as $0.00. Amounts may be written `1,234.56`, `$1,234.56`, `-12.00`, `(12.00)` or `12.00-`; taxes, fees and
deductions written as negative numbers, as some exports show them, are read as their size. A negative gross or net pay is
refused: enter a reversal by hand.

**Preview** reads the file and saves nothing. It shows:

- every column of the file and what it is read as. Every column the mapping does not name is shown as **ignored, not
  kept**: it is never read, so whatever it holds (an SSN, an EIN, a bank account or routing number, an address) never
  reaches the database. A header that itself looks like a number (a data row read as the header) is shown as "Column N";
- each row: new, already recorded (the same pay date, employee and gross pay is recorded for the player), or repeated in
  the file;
- the lines that could not be read, by line number. A problem never quotes the line, which may hold an ID number.

**Import** records the new rows and keeps the mapping (column names only) for the player's next import. The file itself is
never stored. Importing the same file again, or an overlapping one, records nothing twice.

### A made-up example

```csv
Check Date,Worker,SSN,Period Begin,Period End,Gross,EE Taxes,ER Taxes,Service Fee,Deductions,Net,Bank Account
1/15/2031,Owner,900-00-0000,1/1/2031,1/15/2031,"5,000.00",1100.00,382.50,45.00,250.00,"3,650.00",000000000000
```

with the mapping: pay date `Check Date`, period start `Period Begin`, period end `Period End`, employee `Worker`, gross
`Gross`, net `Net`, taxes withheld `EE Taxes`, employer taxes `ER Taxes`, fees `Service Fee`, other deductions
`Deductions`, date format `M/d/yyyy`. `SSN` and `Bank Account` are ignored and never kept.

## API

Every route takes `entityId`; one not on the account is 403, a pay run that is not that player's (or does not exist) is 404.

| Route | What it does |
| --- | --- |
| `GET /api/payroll/pay-runs?entityId=&year=` | The player's pay runs, newest pay date first; with `year`, only that year's. |
| `GET /api/payroll/pay-runs/{id}` | One pay run. |
| `POST /api/payroll/pay-runs` | Records one by hand (201); 409 when the same pay date, employee and gross is recorded. |
| `PUT /api/payroll/pay-runs/{id}` | Edits one; 409 as above. |
| `DELETE /api/payroll/pay-runs/{id}` | Deletes one. |
| `GET /api/payroll/totals?entityId=&year=` | Totals by month and for the year (this year when none is given), and the years with pay runs. |
| `GET /api/payroll/imports/settings` | The player's saved mapping, or the default one (`saved: false`). |
| `POST /api/payroll/imports/preview` | Reads a file through a mapping; saves nothing. |
| `POST /api/payroll/imports` | Records the new rows and keeps the mapping. |

The file goes as text in the request (2 MB at most), with the mapping.
