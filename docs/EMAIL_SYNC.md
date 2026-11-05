# Inbound email (Gmail / Outlook)

Received mail is pulled into Conversations by **polling** (no public webhook, Pub/Sub topic or Graph subscription needed).

| | |
|---|---|
| Switch | `EMAIL_SYNC_ENABLED=true` (default off). `POST /email/sync` (Owner/Admin) runs the same code on demand; `GET /email/sync/status` shows per-mailbox health. |
| Interval | every 2 minutes, 50 messages per mailbox per run (a backlog drains over several runs) |
| First run | the last 7 days of the inbox |
| Gmail | `users/me/history` (messageAdded, INBOX) from the stored historyId; expired history (404) falls back to a 7-day resync. `messages.get?format=full` + `attachments.get`. Mail with SENT/DRAFT labels is skipped. |
| Outlook | Graph `mailFolders/inbox/messages` ordered by `receivedDateTime`, cursor = newest `receivedDateTime`; RFC headers from `internetMessageHeaders`; file attachments from `/attachments`. |
| Scopes | already requested at connect time: Gmail `gmail.readonly gmail.send gmail.modify`, Outlook `offline_access Mail.Read Mail.Send` (**mailboxes connected before these scopes were added must be reconnected**) |
| Tokens | refreshed automatically 5 minutes before expiry (refresh token stored encrypted); a revoked token sets status `reconnect_required` and stops that mailbox until reconnected |

## Threading
* One conversation per **correspondent address** on a connected mailbox - the same key outbound sends use (thread = the contact's
  address, account = the OAuth connection; backfilled `legacy` conversations are adopted), so your answer and their reply share a thread.
* Inside it, `In-Reply-To` / `References` are matched against the stored `Message-ID`s: the reply gets `replyTo` set to the mail it answers.
  (Mails we send do not have a known `Message-ID` - Gmail/Graph do not return it from `send` - so replies to *our* mails link only when the
  customer's mail itself is referenced; the grouping by address still keeps everything in one place.)
* Dedupe key = the provider's message id, so overlapping history windows never double-store.

## Bodies, safety
`Content` = `"subject\n\nplain text"`; `subject` and `htmlBody` are separate fields on `MessageDto`. HTML is sanitized (scripts, event handlers,
iframes/forms removed; only http/https/mailto/tel links, forced to `rel="noopener noreferrer nofollow" target="_blank"`; remote images
dropped - no tracking pixels). Attachments (<= 25 MB, not inline) are copied into our storage. Senders that are not contacts become
auto-created contacts (name from the `From` display name).

## What you must set up (OAuth is not testable on localhost)
1. Google Cloud console: OAuth client (web) with redirect URI `https://<PUBLIC_URL>/email/connect/gmail/callback`, Gmail API enabled,
   scopes above on the consent screen (restricted scopes need Google verification for production use). Secrets `GOOGLE_CLIENT_ID`, `GOOGLE_CLIENT_SECRET`.
2. Azure app registration: redirect `https://<PUBLIC_URL>/email/connect/outlook/callback`, delegated permissions `Mail.Read Mail.Send offline_access`;
   secrets `MICROSOFT_CLIENT_ID`, `MICROSOFT_CLIENT_SECRET` (optional `MICROSOFT_TENANT_ID`, default `common`).
3. A public HTTPS `PUBLIC_URL` (ngrok - see `docs/ngrok.example.yml`) so the browser can return to the callback.
4. Connect the mailbox in the app, then `EMAIL_SYNC_ENABLED=true` (or call `POST /email/sync` to test).
