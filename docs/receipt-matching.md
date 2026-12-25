# Receipt matching (#20)

The Receipts page has a **To match** list for the selected player:

- **Receipts without a charge**: confirmed receipts (from any month) that are not matched yet. Each one lists the
  same player's charges with the same amount (in cents, same currency) posted within the matching window, closest
  date first. **Match** records `ReceiptMatched` on the charge's account-period stream in the ledger; the Documents
  module then marks the receipt matched. A matched receipt can be unmatched from the receipts table.
- **Charges without a receipt**: the month's charges (money out) with no receipt. **No receipt needed** dismisses one
  (a bank fee, a card payment); it can be brought back from "Marked as needing no receipt".

Receipts and charges never match across players. A matched receipt's figures are locked, and a matched charge cannot
move to another player, until it is unmatched.

## Matching window

By default a charge is suggested when it posts on the receipt date or up to 5 days after it. Change it in
`appsettings.json` (or `appsettings.Local.json`):

```json
{
  "Ledger": {
    "ReceiptMatching": { "DaysBefore": 0, "DaysAfter": 5 }
  }
}
```
