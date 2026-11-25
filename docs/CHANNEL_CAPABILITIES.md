# Channel capabilities (checked against official docs, 2026-11-06)

What each provider's API lets the CRM do. The same data is served by
`GET /communications/channels/{channel}/capabilities` (code: `ChannelCapabilities`), so the UI never hard-codes it.

"CRM" = the change happens inside our database for every CRM user. "Customer" = it also reaches the customer's app.

| Channel | Edit (CRM) | Delete (CRM) | Edit for customer | Delete for customer | React | Sticker | Voice |
|---|---|---|---|---|---|---|---|
| **Telegram** | yes | yes | **yes** (`editMessageText` / `editMessageCaption`) | **yes** (`deleteMessage`, only < 48 h) | **yes** (`setMessageReaction`, one reaction per message for the bot) | **yes** (`sendSticker` WEBP/TGS/WEBM) | **yes** (`sendVoice`, OGG/Opus) |
| **WhatsApp** | yes | yes | **no** (no edit API) | **no** (no revoke API) | **yes**, but only to messages *received* from the customer (`type: reaction`) | **yes** (`type: sticker`, WebP) | **yes** (`type: audio`, `voice: true`, OGG/Opus) |
| **Instagram** | yes | yes | **no** (not documented) | **no** (not documented) | **yes** (`sender_action: react` / `unreact`) | **no** (only `like_heart`) | **as audio** (browser recordings are converted to M4A with ffmpeg and sent as a plain `audio` attachment; no voice-note bubble) |
| **Email** | yes | yes | no | no | no | no | no |
| **SMS** | yes | yes | no | no | no | no | no |
| Notes / calls | yes | yes | n/a | n/a | no | no | no |

* **Edit/delete "for customer" = no** never blocks the action: the CRM edit/delete still happens and the response says
  `providerSync: { status: "not_supported" }`. Hard failures (provider down, 48 h window) come back as
  `providerSync: { status: "failed", code }` - the CRM change is kept either way.
* **Delete for everyone on Email/SMS** is refused (`422 channel_feature_not_supported`): sent mail/SMS cannot be recalled,
  only "delete for me" is allowed.
* **Pin** is a CRM feature on every channel (nothing is sent to the provider; Telegram's `pinChatMessage` behaviour in
  private chats is not documented, so it is deliberately not used).

## Inbound (customer -> CRM)

| Event | Telegram | WhatsApp | Instagram |
|---|---|---|---|
| Customer edits a message | `edited_message` - handled | not documented | `message_edit` - handled |
| Customer deletes a message | **no update exists** for ordinary private chats | not documented | `message.is_deleted` - handled |
| Customer reacts | `message_reaction` - handled (needs `allowed_updates`, set by our `setWebhook`; Telegram may only deliver it when the bot can see reactions in that chat) | `type: reaction` - handled (shape not in the pages checked) | `reaction` (`react`/`unreact`) - handled |
| Button pressed | `callback_query` - handled (acknowledged + stored) | n/a | n/a |

## Sending limits (used for validation in Part E)

| | Telegram | WhatsApp | Instagram |
|---|---|---|---|
| Image | 10 MB (photo upload) | JPEG/PNG, 5 MB | PNG/JPEG, 8 MB |
| Video | 50 MB | MP4/3GP, 16 MB, H.264+AAC | MP4/OGG/AVI/MOV/WEBM, 25 MB |
| File | 50 MB | PDF/Office/txt, 100 MB | PDF, 25 MB |
| Audio / voice | voice: OGG/Opus (1 MB for playback as a voice note, larger sent as a file); audio MP3/M4A 50 MB | AAC/AMR/MP3/M4A/OGG-Opus, 16 MB; voice note icon only up to 512 KB | AAC/M4A/WAV/MP4, 25 MB |
| Sticker | WEBP/TGS/WEBM | static WebP 100 KB, animated 500 KB | none |
| Text | 4096 chars | 4096 | 1000 **bytes** |
| Messaging window | none | **24 h** after the customer's last message, then templates only | **24 h** (7 days human-agent tag) |

## Caveats / things the docs do not say

* Instagram User Profile API was verified on the Facebook-Login documentation page; the app uses Instagram Login
  (`graph.instagram.com`), where the same node/fields are used. Profile fetch failures are classified and retried
  (see `ProfileRefreshService`).
* WhatsApp: removing a reaction (empty `emoji`) and inbound edit/revoke/reaction payloads are not spelled out on the
  pages read; we send/parse the conventional shapes and surface any provider rejection as `providerSync.failed`.
* Telegram: whether bots may delete a customer's *incoming* private-chat messages and whether `pinChatMessage` works
  in private chats were not confirmed on the pages read; delete-for-everyone of an inbound message is attempted and a
  rejection is reported in `providerSync`.
* Instagram human-agent tag parameter name is not documented on the pages read (not implemented).
* The Instagram webhook field matrix page (`/webhooks/fields`) returned 404 - `message_edit` / `messaging_reactions`
  subscription names should be double-checked in the App Dashboard.

Sources: Meta developer docs (Instagram messaging API with Instagram Login, webhooks + examples; WhatsApp Cloud API
messages / reaction / audio / sticker / image / video / document / webhooks components) and
core.telegram.org/bots/api.
