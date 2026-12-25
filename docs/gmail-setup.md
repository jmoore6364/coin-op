# Gmail pickup setup

Coin-Op can pick up receipts from one Gmail mailbox (#18). It reads only messages under one label (`Receipts` by default) and turns each one into receipts, the same way an upload does:

- every attached photo (JPEG, PNG, HEIC) or PDF becomes a receipt;
- a message with no such attachment becomes one receipt of its own: its HTML body, or its text body when it has no HTML;
- a message is picked up once, even if it held no receipt. Its Gmail message id is recorded with its receipts.

Picked-up receipts are filed under the player (business or Personal) that was selected when you connected. They show on the Receipts page with the source "email".

Coin-Op asks Google for read-only access (`gmail.readonly`) and nothing else: it can never send, delete, label or change mail. It stores no password for any mailbox. To get receipts from other mailboxes (a work address, a second account), forward them into the Gmail label; see the last step.

The pickup is off until you finish these steps. Until then the settings screen says "Not set up" and nothing contacts Google.

## 1. Create a Google Cloud project

1. Open <https://console.cloud.google.com/> signed in as the Gmail account the receipts go to.
2. Create a project (any name, for example "Coin-Op"), and select it.
3. Go to **APIs & Services > Library**, find **Gmail API**, and click **Enable**.

## 2. Set up the OAuth consent screen

1. Go to **APIs & Services > OAuth consent screen** (in newer consoles: **Google Auth Platform > Branding**).
2. User type: **External**. App name: anything, such as "Coin-Op". Support and developer email: your own address.
3. Scopes (**Data access**): add `https://www.googleapis.com/auth/gmail.readonly` only.
4. Audience: leave the app in **Testing** and add your own Gmail address under **Test users**. An app in Testing needs no Google review, and only the test users can sign in.

   Google lets a refresh token of an app in Testing expire after 7 days. When that happens the settings screen shows "Gmail access was refused. Connect again."; click **Connect Gmail** again. To stop that, publish the app (**Publish app**) and accept the "unverified app" warning when you sign in, which is fine for an app only you use.

## 3. Create the OAuth client

1. Go to **APIs & Services > Credentials > Create credentials > OAuth client ID** (or **Google Auth Platform > Clients**).
2. Application type: **Desktop app**. Name: "Coin-Op local".
3. Copy the **Client ID** and **Client secret**.

A Desktop app client accepts a return address on `localhost` with any port, which suits Coin-Op: Aspire gives the web app a new port on each run, and Coin-Op sends Google back to `http://localhost:<port>/api/documents/mailbox/callback`, the address you opened it at.

If you prefer a **Web application** client instead, pin the web port (set `COINOP_WEB_PORT`, for example to `4200`, before `aspire run`), add `http://localhost:4200/api/documents/mailbox/callback` under **Authorized redirect URIs**, and set `CoinOp:Gmail:RedirectUri` to the same address in step 4.

## 4. Put the client id and secret in user secrets

Never put them in `appsettings.json`, `appsettings.Local.json` or any other file in the repo. From the repo folder:

```powershell
dotnet user-secrets --project src/CoinOp.Api set "CoinOp:Gmail:ClientId" "<client id>"
dotnet user-secrets --project src/CoinOp.Api set "CoinOp:Gmail:ClientSecret" "<client secret>"
```

They are kept in your user profile (`%APPDATA%\Microsoft\UserSecrets\coinop-api\secrets.json`), outside the repo. Environment variables work as well: `CoinOp__Gmail__ClientId` and `CoinOp__Gmail__ClientSecret`.

Optional settings, in user secrets or `appsettings.Local.json` (none of them is secret):

| Setting | Default | Meaning |
| --- | --- | --- |
| `CoinOp:Gmail:Label` | `Receipts` | The Gmail label to pick receipts up from. |
| `CoinOp:Gmail:PickupMinutes` | `15` | How often the pickup runs on its own. `0` turns the timer off; **Pick up now** still works. |
| `CoinOp:Gmail:MaxMessages` | `50` | How many of the newest messages under the label each run looks at. |
| `CoinOp:Gmail:RedirectUri` | (the address you opened the app at) | Only for a Web application client, see step 3. |

Restart the app (`aspire run`) after changing them.

## 5. Make the label

In Gmail, create a label named `Receipts` (or the name you set). Put a receipt or two under it to try the pickup.

## 6. Connect

1. Open Coin-Op, select the player the receipts belong to, and open **Settings** (bottom of the menu).
2. Click **Connect Gmail**. Google asks you to sign in and to allow read-only access to your mail; allow it.
3. Google sends you back to Settings, which now shows the connected address.
4. Click **Pick up now**, or wait for the timer. The receipts appear on the Receipts page.

The refresh token Google gives Coin-Op is stored in its database protected with ASP.NET Data Protection; the protection keys are in your user profile (`%LOCALAPPDATA%\ASP.NET\DataProtection-Keys`), not in the repo or the database. A database backup alone cannot be used to read your mail. On a new PC, or if those keys are removed, the settings screen asks you to connect again.

To stop: click **Disconnect** in Settings, which deletes the stored token. Also remove Coin-Op's access at <https://myaccount.google.com/permissions> to revoke the token at Google.

## 7. Forward other mailboxes into the label

Coin-Op never signs in to other mailboxes. Forward their receipts to the Gmail address instead, and let a Gmail filter put them under the label:

1. In the other mailbox, set up forwarding (all mail, or a rule for receipts only) to your Gmail address. Gmail-to-Gmail forwarding asks you to confirm a code sent to the Gmail address.
2. In Gmail, go to **Settings > Filters and blocked addresses > Create a new filter**. Match the forwarded mail, for example **To** the other address, or **From** the shops that send you receipts, or the words "receipt" or "invoice".
3. Choose **Apply the label: Receipts** (and **Skip the Inbox** if you like), then **Create filter**.

You can also forward a single receipt by hand to yourself and label it `Receipts`.
