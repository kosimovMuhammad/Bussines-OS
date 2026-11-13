# Frontend handoff - Telegram-style chat

Machine-readable contract: [`swagger.json`](swagger.json) (regenerated after every backend part).
This file explains the chat-specific behaviour the schema cannot. Sections are marked with the backend part
that introduced them; **nothing in an earlier section is removed when a later part lands** (old send
endpoints keep working).

> **Deploy order:** the new endpoints need these EF migrations applied to the database first:
> `InstagramUniqueActiveOnly`, `TelegramChatLinkPerBot`, `MakeConversationIdRequired`, `AddContactProfileFields`, `AddMessageActions`, `AddPendingAttachments`, `AddSmsAccounts`, `AddInboundEmail`, `AddCallLogs`
> (plus whatever later parts add - see the section "Migrations" at the bottom).

---

## 0. Conventions

- Base path: API root, JWT in `Authorization: Bearer <token>`. All chat endpoints require the *Communications* module.
- IDs are strings (GUID). Timestamps are ISO-8601 UTC.
- **Error shape** (every endpoint):
  ```json
  { "statusCode": 404, "error": "Not Found", "message": "Conversation not found" }
  ```
  `message` is a string, **or** for coded errors an object `{ "code": "...", "message": "..." }` - translate by `code`
  (see the error-code table). Validation errors (422) have `message: string[]`.
- Status codes used for provider failures: `401` reconnect the account, `422` the provider rejected the request
  (or the channel does not support the action), `429` rate limited (`Retry-After` header), `503` provider
  unreachable / timeout (retry).
- A conversation the user may not see is **404**, never 403.

## 1. Part B - conversations (read side)

Visibility rules (enforced by the server, the UI just renders what it gets):
- A conversation **with a contact** follows the contact's branch scoping.
- A conversation **without a contact** (`isLinked: false`, an unlinked Telegram/Instagram chat) is visible to
  **Owner and Admin only** until it is linked to a contact.

### `GET /conversations`
Query: `channel` (`Whatsapp|Email|ManualNote|PhoneCall|Telegram|Instagram|Sms`), `search`, `assignedTo`
(user id, `me`, or `none`), `unreadOnly` (bool), `archived` (bool, default `false`; `true` = archived only),
`linked` (`true|false`), `cursor`, `limit` (1-100, default 30).
Sorted by last activity, newest first. Page with `nextCursor` (opaque) while `hasMore`.

```ts
interface ConversationDto {
  id: string; channel: string; channelAccountId: string;
  contactId: string | null; isLinked: boolean;
  displayName: string;        // contact name, else provider name, else @username, else external id
  username: string | null; avatarUrl: string | null; isVerified: boolean;   // avatarUrl is a short-lived signed URL
  lastMessagePreview: string | null; lastMessageAt: string | null;
  lastMessageDirection: 'Inbound' | 'Outbound' | null;
  lastMessageStatus: 'Received'|'Sent'|'Failed'|'Queued'|'Delivered'|'Read' | null;
  lastInboundAt: string | null;
  unreadCount: number;        // for the CURRENT user
  isArchived: boolean; assignedUserId: string | null; assignedUserName: string | null;
  windowExpiresAt: string | null; // WhatsApp only: lastInboundAt + 24h. After it only templates may be sent.
  createdAt: string;
}
interface ConversationPageDto { items: ConversationDto[]; nextCursor: string | null; hasMore: boolean }
```

### `GET /conversations/{id}`  -> `ConversationDto`

### `GET /conversations/{id}/messages?before=<messageId>&limit=50`
Returns the newest `limit` messages **oldest-first**; to load older history pass `nextBefore` as `before`.

```ts
interface MessagePageDto { items: MessageDto[]; nextBefore: string | null; hasMore: boolean }
interface MessageDto {
  id: string; conversationId: string; contactId: string | null;
  channel: string; direction: 'Inbound' | 'Outbound';
  content: string;            // "" when isDeleted - render a "message deleted" placeholder
  status: string; errorCode: string | null; timestamp: string;
  senderUserId: string | null; senderName: string | null; senderExternalId: string | null;
  replyTo: { id: string; senderName: string | null; direction: string; preview: string; isDeleted: boolean; hasAttachment: boolean } | null;
  forwardedFromMessageId: string | null;
  reactions: { emoji: string; count: number; reactedByMe: boolean; userIds: string[] }[];
  attachments: { id: string; type: 'Image'|'Video'|'Audio'|'Voice'|'File'|'Sticker'; mimeType: string; sizeBytes: number;
                 fileName: string|null; durationSec: number|null; waveform: string|null /* base64 bytes */;
                 width: number|null; height: number|null; url: string /* signed, expires */ }[];
  isEdited: boolean; editedAt: string | null;
  isDeleted: boolean; deletedAt: string | null;   // deleted for everyone
  isPinned: boolean; pinnedAt: string | null;
  deliveredAt: string | null; readAt: string | null;
}
```
Messages the current user "deleted for me" are simply not returned.

### `POST /conversations/{id}/read`
Body (optional): `{ "messageId": "..." }` - mark read up to that message; omitted = up to the newest.
The marker only moves forward. Returns `{ conversationId, lastReadMessageId, unreadCount }`.

### `PATCH /conversations/{id}`
Body: `{ "isArchived"?: bool, "assignedUserId"?: string, "clearAssignee"?: bool }` (at least one). Returns `ConversationDto`.
`404` if the assignee is not a user of the company. Conversations are archived, never deleted.

### `GET /conversations/unread-counts`
```json
{ "total": 3, "totalConversations": 2,
  "channels": [ { "channel": "Telegram", "unreadCount": 2, "unreadConversations": 1 } ] }
```
For the channel tabs. Archived conversations are excluded. Channels with nothing unread are absent.

### Right-panel lists for the open contact
`GET /deals?contactId=`, `GET /tasks?contactId=`, `GET /meetings?contactId=` (all three work).

### Instagram reconnect (error codes)
`POST /instagram/...` connect now succeeds when the same Instagram account has an *inactive* record anywhere.
If it is **actively connected in another workspace**: `409` with `message.code = "instagram_account_already_connected"`.

## 2. Part C - names and avatars

- `displayName`, `username`, `avatarUrl`, `isVerified` on `ConversationDto` are filled by a background job
  (every 2 minutes, new chats first, refreshed every 7 days). A brand-new chat may show the placeholder name
  (`Telegram 123`, `Instagram 456`) for up to a couple of minutes - then the name and avatar appear. Re-fetch the
  conversation (or listen for `ContactProfileUpdated` once Part H lands).
- Sources: Instagram User Profile API, Telegram `update.from` + profile photo, WhatsApp `contacts[].profile.name`
  (**WhatsApp has no avatar API** - show initials).
- A contact's name follows the provider **only while `nameSource` is Auto** (system-created from a chat). Editing a
  contact's name in the CRM makes it Manual and it is never overwritten again.
- Avatars live in our storage; `avatarUrl` is a signed URL - do not cache it long term.

## 3. Error codes

| code | status | meaning |
|---|---|---|
| `instagram_account_already_connected` | 409 | Instagram account is active in another workspace |

(Part D codes are listed in section 6.)

(More are added by later parts.)

## 4. SignalR (existing)

Hub `/hubs/messaging`, token as `?access_token=`. Event **`newCommunication`** with the legacy `CommunicationDto`
(`id, companyId, contactId, contactName, channel, direction, content, providerMessageId, status, timestamp, aiSummary`)
is still emitted for every stored message. Richer events arrive with Part H.

## 5. Migrations

| migration | purpose |
|---|---|
| `InstagramUniqueActiveOnly` | Instagram account id unique among active accounts only |
| `TelegramChatLinkPerBot` | Telegram chat links unique per (company, bot, chat) + backfill |
| `MakeConversationIdRequired` | every message has a conversation (aborts if any NULL) |
| `AddContactProfileFields` | profile columns on conversations, `contacts.nameSource` + conservative backfill |
| `AddMessageActions` | `communications.buttonsJson`, `conversations.isBlocked*`, `message_reports` table |
| `AddPendingAttachments` | `pending_attachments` table, `message_attachments.linkUrl/linkTitle` |
| `AddSmsAccounts` | `sms_accounts` table |
| `AddInboundEmail` | mailbox sync cursor columns, email subject/html/Message-ID on communications |
| `AddCallLogs` | `call_logs` table |
| `AddUserLastSeenAt` | `users.lastSeenAt` (nullable) for presence |

## 6. Part D - message actions

All endpoints are under the *Communications* module. Responses that change a message return
`{ message: MessageDto, providerSync: { status, code } }`:

| `providerSync.status` | meaning |
|---|---|
| `synced` | the provider accepted the change |
| `not_supported` | this channel's API cannot do it - the CRM change **did** apply (`code: channel_feature_not_supported`) |
| `failed` | provider call failed (`code`: `provider_unavailable`, `provider_unauthorized`, `provider_rate_limited`, `provider_rejected`, `telegram_delete_window_expired`, `whatsapp_react_inbound_only`, ...) - the CRM change **did** apply |
| `skipped` | nothing to sync (delete-for-me, message never reached the provider, no change) |

`MessageDto` additionally has `buttons: { text, url?, callbackData? }[][] | null` (Telegram inline keyboard).
`ConversationDto` additionally has `isBlocked`.

### Capabilities - `GET /communications/channels/{channel}/capabilities`
`{ channel, canEditLocal, canDeleteLocal, canEditForCustomer, canDeleteForCustomer, canReact, canReply, canPin,
canForward, canSendSticker, canSendVoice, canSendImage, canSendVideo, canSendFile, maxFileSizeMb, hasMessagingWindow }`.
Use it to show/hide menu items. The full table and sources: [`docs/CHANNEL_CAPABILITIES.md`](docs/CHANNEL_CAPABILITIES.md).

### Send - `POST /conversations/{id}/messages` (all channels)
```ts
{ text?: string; replyToMessageId?: string; templateId?: string;       // CRM message template ({{firstName}} ... filled in)
  subject?: string;                                                    // email only
  buttons?: { text: string; url?: string; callbackData?: string }[][]; // Telegram only
  whatsAppTemplate?: { name: string; languageCode: string };           // WhatsApp, REQUIRED outside the 24h window
  attachmentIds?: string[] }                                           // Part E
```
Returns `MessageDto`. Errors: `422 whatsapp_window_expired` (use `windowExpiresAt` on the conversation to disable the
composer and offer templates), `403 conversation_blocked`, `422 channel_feature_not_supported` (buttons on
non-Telegram, reply on SMS), plus the usual `401/422/429/503` provider errors - a failed send is still stored with
`status: "Failed"` and `errorCode`. The old per-channel send endpoints keep working.

### Other actions
| Request | Notes |
|---|---|
| `PATCH /messages/{id}` `{ text }` | only your own CRM-sent messages (Owner/Admin: any CRM-sent). Old text kept in edit history. Telegram edits reach the customer. 422 `message_not_editable` for customer messages |
| `DELETE /messages/{id}?scope=local\|everyone` | `local` = delete for me. `everyone` = removed for all CRM users (message becomes a placeholder: `isDeleted: true`, empty content) + deleted at the provider where possible (Telegram, < 48 h). Email/SMS: `everyone` is 422 |
| `POST /messages/bulk-delete` `{ ids[], scope }` | `{ items: [{ id, ok, code, providerSync }] }` |
| `POST` / `DELETE /messages/{id}/pin` | CRM-side pin. `GET /conversations/{id}/pinned` lists them (newest pin first) |
| `POST /messages/{id}/forward` `{ targetConversationIds[] }` | forward one message |
| `POST /messages/forward` `{ messageIds[], targetConversationIds[] }` | multi-select; order preserved; `{ messages[], failures[{conversationId,messageId,code,message}] }` (partial success is normal) |
| `POST /messages/{id}/reactions` `{ emoji }` | one reaction per user per message (a new one replaces the old) |
| `DELETE /messages/{id}/reactions?emoji=` | omit `emoji` to remove yours |
| `POST /messages/{id}/report` `{ reason, blockSender? }` | customer messages only. `blockSender` blocks the conversation (sends refused with `conversation_blocked`) |
| `GET /communications/reports?resolved=` | Owner/Admin. `POST /communications/reports/{id}/resolve` |
| `PATCH /conversations/{id}` `{ isBlocked: false }` | unblock - Owner/Admin only (403 otherwise) |
| `POST /ai/suggest-reply` `{ conversationId, instruction? }` | `{ conversationId, suggestions: string[3] }`. Plan-gated (`403` when the plan has no AI), `422 nothing_to_reply_to`. Nothing is sent - put the chosen text in the composer |

### Inbound changes now reflected in the data
Customer edits (`isEdited`), deletes (Instagram unsend -> `isDeleted`), reactions (`reactions[].userIds` only lists CRM
users; customer reactions count in `count`), and Telegram button presses (stored as an inbound message whose
`replyTo` is the keyboard message and whose content is the button label).

### SignalR events (Part D emits these; Part H completes the set)
Same hub, group targeting follows visibility (unlinked -> Owner/Admin; contact with branch -> Owners + that branch).
Payloads are user-neutral (`reactedByMe` is always `false` - derive it from `userIds`).

| event | payload |
|---|---|
| `MessageCreated` | `MessageDto` |
| `MessageUpdated` | `MessageDto` (edited) |
| `MessageDeleted` | `MessageDto` (placeholder) |
| `ReactionChanged` | `{ conversationId, messageId, reactions: MessageReactionDto[] }` |
| `MessagePinned` | `{ conversationId, messageId, isPinned, pinnedAt, pinnedByUserId, message }` |
| `ConversationUpdated` | `{ conversationId, isBlocked? ... }` (partial) |

### New error codes
| code | status | meaning |
|---|---|---|
| `channel_feature_not_supported` | 422 | this channel's API cannot do that |
| `whatsapp_window_expired` | 422 | 24h window closed - send a template |
| `conversation_blocked` | 403 | blocked via a report |
| `message_not_editable` | 422 | only CRM-sent messages can be edited |
| `message_deleted` | 422 | action on a deleted message |
| `message_not_delivered` | 422 | the message never reached the provider |
| `only_customer_messages_can_be_reported` | 422 | |
| `nothing_to_reply_to` | 422 | AI suggest-reply with no customer message |
| `attachment_too_large` / `attachment_type_not_allowed` / `too_many_attachments` / `attachment_expired` / `upload_not_found` / `caption_too_long` | 422 | see section 7 |
| `voice_transcoder_unavailable` | 422 | WhatsApp voice notes need OGG/Opus; the server could not convert (ffmpeg missing) |
| `sticker_not_available` | 422 | built-in sticker files are still being seeded (first minute after start) |

## 7. Part E - attachments, voice, stickers

### Upload flow (same two-step shape as files)
1. `POST /files/presign` with `purpose: "message-attachment"`:
   `{ filename, mimeType, purpose: "message-attachment", conversationId, sizeBytes?, kind? }` -> `{ uploadUrl, s3Key }`.
   `kind` = `"voice"` (a recorded voice note), `"sticker"` or `"file"` (force "send as file"); otherwise the type is guessed from the MIME type.
   The channel's limits are checked **before** you upload (pass `sizeBytes`).
2. `PUT` the bytes to `uploadUrl` (`Content-Type` = the mimeType you presigned with).
3. `POST /files` with `purpose: "message-attachment"`:
   `{ s3Key, filename, mimeType, sizeBytes, purpose, conversationId, kind?, durationSec?, width?, height?, waveform? }`
   -> `PendingAttachmentDto { id, type, fileName, mimeType, sizeBytes, durationSec, waveform, width, height, url, expiresAt }`.
   The server re-checks the real stored size. For voice notes it fills `durationSec` and `waveform` (base64, 64 bars 0-255) itself when
   ffmpeg is installed - otherwise send them yourself (you have them from the recorder).
4. Send: `POST /conversations/{id}/messages { text?, attachmentIds: [id] }`. **One attachment per message** (`too_many_attachments`);
   send several files as several messages. Prepared files expire after 24 h (`attachment_expired`).
   - text + attachment = caption (Telegram/WhatsApp, max 1024 chars, `caption_too_long`). For stickers/audio/voice and on Instagram the text
     is sent as a separate message right before the file.
   - Email and SMS cannot carry attachments (`422 channel_feature_not_supported`).

Limits (also in `docs/CHANNEL_CAPABILITIES.md`): Telegram image 10 MB, other 50 MB; WhatsApp image 5 MB, video/audio 16 MB, file 100 MB,
sticker 500 KB; Instagram image 8 MB, others 25 MB (no stickers, no voice notes). Errors: `attachment_too_large`, `attachment_type_not_allowed`,
`upload_not_found`, `voice_transcoder_unavailable` (WhatsApp needs OGG/Opus: browser recordings are WebM/MP4 and are converted on the server;
this error means ffmpeg is missing there).

### Voice notes
Record in the browser (MediaRecorder), upload with `kind: "voice"` and the measured `durationSec`. The message shows up as an attachment with
`type: "Voice"`, `durationSec`, `waveform`. Inbound voice notes arrive the same way.

### Stickers
`GET /stickers/packs` -> `[{ id, name, stickers: [{ id, pack, emoji, name, url, mimeType: "image/webp", width: 512, height: 512 }] }]`
(built-in packs `smileys` and `business`). Send: `POST /conversations/{id}/messages { stickerId: "heart" }` (or `"business/heart"`).
Instagram has no stickers (422). Customer stickers (Telegram `.webp`, animated `.tgs` -> `mimeType: "application/x-tgsticker"`,
video `.webm`) are stored as attachments of `type: "Sticker"`; render `.tgs` with a Lottie player.

### Inbound media
Photos, videos, files, voice notes, audio and stickers from Telegram, WhatsApp and Instagram are copied into our storage and appear in
`MessageDto.attachments` (`url` is a signed, expiring link). Changes in the DTO:
- `attachments[].url` can be **null**: the provider file could not be fetched (e.g. Telegram files over 20 MB) - show a "file unavailable" placeholder.
- `attachments[].type` can be `"Link"` (Instagram shared posts / reels / story mentions): `url` is the target link, `fileName` is its title - render a link card.
- A message with only a file has `content: ""`; the conversation preview reads `[Photo]`, `[Video]`, `[Voice message]`, `[Sticker]`, `[File] name`, `[Link]`.
- Forwarding a media message re-sends its file to the target channel (subject to that channel's limits - per-target failures are reported).

## 8. Part F - SMS

- Connect a gateway (Owner/Admin): `GET /sms/providers` (fields to render per provider, `verified`, notes), `POST /sms/accounts { provider: "OsonSms" | "SmsTo", senderId, credentials: { ... } }`, `GET /sms/accounts`, `DELETE /sms/accounts/{id}`. Secrets are never returned. `callbackUrl` on an account is what to register at the gateway for delivery reports.
- **Start a thread**: `POST /conversations { contactId, channel }` -> `ConversationDto` (find-or-create). Works for `Sms`, `Whatsapp`, `Email`, `ManualNote`. `Telegram`/`Instagram` -> `422 customer_must_message_first` (the customer has to write first). Other codes: `no_sms_account`, `no_whatsapp_account`, `no_email_account`, `invalid_sms_number`.
- Then send with the unified `POST /conversations/{id}/messages { text }`. SMS: max 1000 chars (`sms_too_long`), no attachments/replies/reactions (`channel_feature_not_supported`).
- Status: `Queued -> Sent -> Delivered | Failed` (`MessageUpdated` event when the gateway reports). Inbound SMS is not available (no documented gateway webhook).
- Migration: `AddSmsAccounts`. Provider details and open questions: `docs/SMS_PROVIDERS.md`.

## 9. Part G - inbound email

- Mail from connected Gmail/Outlook mailboxes appears as `Email` conversations (one per correspondent address) with `direction: "Inbound"`. `MessageDto.subject` and `MessageDto.htmlBody` (already **sanitized** - render it directly, preferably in a sandboxed container; fall back to `content` when `htmlBody` is null). `content` is `"subject\n\nplain text"`. Attachments arrive as normal `attachments[]`. `replyTo` is set when the mail answers an earlier one.
- Sync health: `GET /email/sync/status` -> `[{ connectionId, provider, syncedAt, error }]`; `error` = `null | reconnect_required | provider_unavailable | rate_limited | provider_error` - show a "reconnect your mailbox" banner for `reconnect_required`. `POST /email/sync` (Owner/Admin) = "check mail now".
- Polling every 2 min when the server runs with `EMAIL_SYNC_ENABLED=true`. Setup notes: `docs/EMAIL_SYNC.md`. Mailboxes connected before inbound scopes were requested need a reconnect.
- Migration: `AddInboundEmail` (`oauth_connections` sync columns, `communications.subject/htmlBody/internetMessageId`).

## 10. Part H - real-time (SignalR hub `/hubs/messaging`)

Connect with the JWT as `?access_token=`. Events are delivered to the **people who may see the conversation** (unlinked chat -> Owner/Admin; contact with a branch -> Owners + that branch; otherwise everybody in the company). Payloads are the same for every viewer (`reactedByMe` is always false - derive it from `userIds`; unread counters are personal, see `UnreadCountsChanged`).

### Server -> client events
| event | payload | when |
|---|---|---|
| `MessageCreated` | `MessageDto` | any new message: inbound (all channels, incl. email), sent from the CRM (unified **and** the old send endpoints), notes, forwards |
| `MessageUpdated` | `MessageDto` | customer or CRM edit, delivery status change (SMS delivered/failed) |
| `MessageDeleted` | `MessageDto` (placeholder, `isDeleted: true`) | deleted for everyone / customer unsent |
| `ReactionChanged` | `{ conversationId, messageId, reactions[] }` | reaction added/removed by anyone |
| `MessagePinned` | `{ conversationId, messageId, isPinned, pinnedAt, pinnedByUserId, message }` | |
| `ConversationUpdated` | `ConversationUpdateDto` = `{ conversationId, channel, contactId, displayName, username, avatarUrl, isVerified, lastMessageId, lastMessagePreview, lastMessageAt, lastMessageDirection, lastMessageStatus, isArchived, isBlocked, assignedUserId }` | after every new message; archive/assign/block changes |
| `UnreadCountsChanged` | to **everyone with access**: `{ conversationId, channel }` (a customer message arrived - refetch `GET /conversations/unread-counts`); to **the reader's own tabs**: `{ conversationId, channel, unreadCount }` after they read | |
| `ContactProfileUpdated` | `ConversationUpdateDto` | the name/avatar/verified badge was fetched or refreshed |
| `Typing` | `{ conversationId, userId, userName, at }` | only to others who have that chat open (joined) |
| `ReadReceipt` | `{ conversationId, userId, lastReadMessageId, readAt }` | only to people who have that chat open |
| `newCommunication` | legacy `CommunicationDto` | still emitted, kept for old clients |

### Client -> server methods (`connection.invoke(...)`)
| method | returns | notes |
|---|---|---|
| `JoinConversation(conversationId)` | `bool` | call when a chat is opened; `false` = no such conversation / not visible (same answer for both). Needed for `Typing` and `ReadReceipt` |
| `LeaveConversation(conversationId)` | - | call when the chat is closed |
| `Typing(conversationId)` | - | send at most every ~3 s while the user types; ignored unless joined |
| `MarkRead(conversationId, messageId?)` | `ConversationReadResultDto \| null` | same as `POST /conversations/{id}/read`; `null` = not visible |

Reconnects drop group membership: call `JoinConversation` again for the open chat after `onreconnected`.

Scale-out: set `REDIS_CONNECTION_STRING` on every API instance (Redis backplane; off by default). `docker-compose.yml` has a Redis service.

## 11. Part I - internal calls (user <-> user, WebRTC)

Full description: `docs/CALLS.md`. Summary for the client:
- **Hub methods:** `CallInvite(toUserId, video) -> { ok, callId, reason, timeoutSec }`, `CallAccept(callId)`, `CallReject(callId)`, `CallBusy(callId)`, `CallEnd(callId)`, `SdpOffer(callId, sdp) -> bool`, `SdpAnswer(callId, sdp) -> bool`, `IceCandidate(callId, candidate) -> bool`.
- **Events:** `CallInvite {callId, fromUserId, fromName, video, at, timeoutSec}` (ring!), `CallAccept {callId, byUserId}`, `CallReject {callId, userId}`, `CallBusy {callId, userId}`, `CallEnd {callId, reason, durationSec?, by}`, `CallTimeout {callId, reason, by}`, `CallAnsweredElsewhere {callId}` (stop ringing on this tab), and relayed `SdpOffer` / `SdpAnswer` / `IceCandidate` as `{ callId, fromUserId, data }` (`data` = `{ sdp }` or the candidate object).
- **Who sends the offer:** the caller, after `CallAccept`. Callee answers with `SdpAnswer`. Both trickle `IceCandidate`s.
- `GET /calls/ice-servers` -> `{ iceServers, ttlSeconds, expiresAt }` for `RTCPeerConnection`. `GET /calls/history?withUserId=&before=&limit=&all=` for the call list (fix 2026-11-07: both `/calls/*` routes used to answer 403 `Role does not have this permission` for every role, including Owner, because the controller declared no permission module; they now need `communications.read`, which all roles have). By default it returns only the caller's own calls (participant view: `direction`, `outcome` from the caller's side). `all=true` returns every call of the company and is Owner/Admin only (others get 403); calls the viewer is not part of read from the caller's side (`direction: "Outgoing"`, `otherUser*` = the callee). Every item now also has `callerUserId` / `calleeUserId` to show who called whom. A missed call also creates an in-app notification of type `MissedCall` (`relatedEntityType: "call"`, see section 13 for the ringing notification).
- Calling customers on Telegram/Instagram/WhatsApp is not possible through their APIs.
- Migration: `AddCallLogs` (`call_logs`).

## 12. Round 2 - items from BACKEND_REQUESTS.md (2026-11-07)

### Link a conversation to a contact (all channels) - request #2
- `POST /conversations/{id}/link-contact` body `{ contactId }` -> `ConversationDto` (re-linking to another contact is allowed; idempotent for the same one). Telegram/Instagram threads also update their chat-link row, so the old `/telegram/chat-links/{id}/link-contact` and `/instagram/conversation-links/{id}/link-contact` keep working and stay consistent.
- `POST /conversations/{id}/create-contact` body `{ firstName, lastName?, phone?, email? }` -> `{ conversation, contact }` (contact is created in the caller's company/branch like `POST /contacts`, then linked).
- Both emit `ConversationUpdated`. Errors: 404 (conversation/contact not visible), 422 `conversation_not_linkable` (notes belong to their contact).

### Presence - request #3
- CRM users: SignalR event **`PresenceChanged`** `{ userId, isOnline, lastSeenAt }` to the whole company when a user's first tab connects (`isOnline:true, lastSeenAt:null`) or last tab closes (`isOnline:false, lastSeenAt:<utc>`). Initial state: `GET /presence/users` -> `[{ userId, name, isOnline, lastSeenAt }]`, `GET /presence/users/{id}`. Online state is per API instance (single instance today); `lastSeenAt` is persisted.
- Customers: `GET /conversations/{id}/presence` -> `{ conversationId, channel, supported, isOnline, lastSeenAt, lastActivityAt }`. **No channel provider exposes customer presence** (Telegram bots, Instagram, WhatsApp Cloud API, SMS, email), so `supported:false, isOnline:false, lastSeenAt:null` - show the channel name. `lastActivityAt` is the time of the customer's last inbound message (real data; "last wrote ...").

### Search inside one conversation - request #5
`GET /conversations/{id}/messages/search?q=&cursor=&limit=20` -> `{ items: [{ id, conversationId, timestamp, content, direction, senderName, hasAttachments, jumpTo }], nextCursor, hasMore }`, newest first, case-insensitive substring, deleted messages excluded. `jumpTo` is the value for `?around=`.

### Jump to an old message - request #9
`GET /conversations/{id}/messages?around=<messageId>&limit=N` -> a window centred on the message (about N/2 older, the message, the rest newer), oldest-first, same `MessageDto`s. `MessagePageDto` now also has **`nextAfter`** and **`hasNewer`**: `hasMore`/`nextBefore` keep meaning "older exist" (`?before=`), `hasNewer`/`nextAfter` mean "newer exist" (`?after=<messageId>&limit=` returns the next newer page, oldest-first). Use at most one of `before`/`after`/`around` (400 otherwise); unknown/hidden/other-conversation id -> 404 (`around`) or 400 (`before`/`after`).

### WhatsApp templates - request #7
- `GET /whatsapp/templates?accountId=` -> approved templates only (from Meta, cached ~5 min): `[{ name, languageCode, category, status, bodyText, variables[], variableFormat: "positional"|"named", headerFormat, headerText, headerVariables[], footerText, buttons[{type,text,url}] }]`. `variables` = body placeholders in order (`["1","2"]` or `["first_name","code"]`).
- Send: `POST /conversations/{id}/messages { whatsAppTemplate: { name, languageCode, variables?: string[], headerVariables?: string[], headerMediaUrl?: string } }`. `variables` are the values in the order of the template's `variables`. If any of the three is given the server validates against the approved template: 422 `whatsapp_template_not_found`, `whatsapp_template_variables_mismatch`, `whatsapp_template_header_media_required` (IMAGE/VIDEO/DOCUMENT header needs a public https URL). The stored message text is the body with the values filled in. A template without variables can still be sent as just `{ name, languageCode }` (no validation lookup). Button URL variables and quick-reply payloads are not supported yet.
- 422 `no_whatsapp_account` when none is connected.

### GIFs - request #6
- `GET /gifs/search?q=&limit=24&pos=` and `GET /gifs/trending?limit=&pos=` -> `{ items: [{ id, previewUrl, url, mp4Url, width, height }], next }` (`next` = value for `pos`, null at the end). Provider: GIPHY, key in user-secrets `GIPHY_API_KEY` (optional `GIPHY_RATING`, default `pg-13`). Without a key: 422 `gifs_not_configured`.
- Send: `POST /conversations/{id}/messages { gifUrl: item.mp4Url }` (server downloads it from the GIPHY CDN only, sends it as a video; WhatsApp/Instagram do not accept `.gif`, so send the **mp4Url**). 422 `gif_url_not_allowed`, `gif_download_failed`, `channel_feature_not_supported`.
- `GET /communications/channels/{channel}/capabilities` has new **`canSendGif`**: true only for Telegram/WhatsApp/Instagram **and** when `GIPHY_API_KEY` is set. Hide the GIFs tab when false.

### Instagram folders - request #1
**Not available.** Neither the messaging webhooks nor (as far as the provider docs can be verified) the Instagram-Login API give the Primary/General/Requests folder. `GET /conversations?folder=...` answers 422 `channel_feature_not_supported`; `ConversationDto.folder` exists and is always `null`. Keep the sub-tabs hidden.

### Swagger typing - request #10
`swagger.json` now has real success schemas on every action that returns a body (`ConversationDto`, `MessageDto`, `ChannelCapabilitiesDto`, ... 293 of 382 operations; the rest are 204/CSV/webhook endpoints), and every operation documents the error envelope `ApiErrorDto { statusCode, message, error }` for 400/401/403/404/409/422/500. `message` is a string, a `string[]` (validation) or `{ code, message }` (coded errors, see section 3/6). Former anonymous bodies are now named: `SuccessDto { success }`, `ConnectedDto { connected }`, `CountDto { count }`, `CompanyPlanDto { plan }`, `AuthSessionDto { accessToken, user }` (JSON shape unchanged).

## 13. Notifications for every incoming event (2026-11-07)

Every inbound customer message (Telegram, WhatsApp, Instagram, Email; SMS has no inbound path yet) and every internal call creates an in-app notification. No polling needed: use the three SignalR events below on `/hubs/messaging`.

### One row per chat
While a chat's notification is unread, the next message **updates that row** (latest preview, sender name, avatar, `updatedAt`, `count`++) instead of adding another. Once the user reads the chat the row is read; the next message starts a new unread row with `count: 1`. Sort the list by `updatedAt` desc (`GET /notifications` already does).

### `NotificationDto` (new fields appended; old fields unchanged)
`id, type, title, body, relatedEntityType, relatedEntityId, isRead, createdAt, readAt` +
`channel` ("Telegram" | "Whatsapp" | "Instagram" | "Email" | "Sms" | null), `avatarUrl` (presigned, may be null; refetch via the list when it expires), `updatedAt`, `count` (messages this row stands for), `messageId` (newest message), `deepLink`.

| type | title | body | relatedEntityType / relatedEntityId | deepLink |
|---|---|---|---|---|
| `NewMessage` | sender display name | message preview (`[Photo]`, email subject, ...) | `conversation` / conversationId | `/communications?channel=telegram&conversation={id}&message={messageId}` |
| `IncomingCall` | caller name | "Incoming call" / "Incoming video call" | `call` / callId | `/calls?call={callId}` |
| `MissedCall` | caller name | "Missed call" / "Missed video call" | `call` / callId | `/calls?call={callId}` |

`IncomingCall` is read automatically when the call is answered or declined; if nobody answers the **same row** becomes `MissedCall` (unread, moved to the top). `NotificationType` gained `IncomingCall` at the end of the enum (existing numbers unchanged). Older rows (deal assigned, task due, ...) have `channel/avatarUrl/messageId/deepLink = null`, `count = 1`.

### Who gets it
Only users who may see the conversation: unlinked chat -> Owner/Admin; contact with a branch -> Owners + that branch; contact without a branch -> everyone active in the company. Suspended/invited users get nothing. A user who switched off **InApp** for `NewMessage` (`PUT /users/me/notification-preferences`) gets no rows and no events for chat messages.

### SignalR events (sent only to the affected user's own tabs)
| Event | Payload |
|---|---|
| `NotificationCreated` | `NotificationDto` - add to the top of the list |
| `NotificationUpdated` | `NotificationDto` - replace the row with the same `id` (new message in the same chat, or it was marked read) |
| `UnreadNotificationCountChanged` | `{ unreadCount }` - number of unread **rows** (one per chat), use it for the bell badge |

All the other notification types (deal assigned, task due, ...) also fire `NotificationCreated` now. Marking one read (`PATCH /notifications/{id}/read`) fires `NotificationUpdated`; `PATCH /notifications/read-all` fires only `UnreadNotificationCountChanged` with `0` (mark every row read locally).

### Read on open
`POST /conversations/{id}/read` (and the hub's `MarkRead`) also marks that chat's notification read for the caller and fires `NotificationUpdated` + `UnreadNotificationCountChanged`. If a specific older `messageId` is passed and newer messages are still unread, the notification stays unread.

## 14. Read-only legacy threads, AI rate limit, voice capability (2026-11-07)

### Read-only conversations (`canSend`)
`ConversationDto` (list, detail) gained `canSend: boolean` (default `true`) and `readOnlyReason: string | null`. Backfilled threads whose chat/recipient could not be recovered (`legacy:*` threads) are `canSend = false`; reasons: `no_telegram_chat`, `no_phone_number`, `no_instagram_recipient`, `no_email_address`. Disable the composer for them and show a translated hint. History stays readable.
Sending (or edit/delete/react for the customer) on such a thread answers **422** `{ message: { code: "conversation_read_only", message } }` - no message row is created. A legacy thread that is only a duplicate of a chat which has its own conversation still sends (it is routed to the contact's chat), so it stays `canSend = true`. Where the contact's chat link was unclaimed it is re-attached automatically on server start.

### AI quota (Gemini free tier, 20 requests/day)
When the model quota is exhausted `POST /ai/suggest-reply` (and other AI calls) answer **429** with the `Retry-After` header **and** `retryAfter` (seconds) in the body: `{ statusCode: 429, error, message, retryAfter }`. Disable the "suggest" button until then. Provider outage / bad server key -> **503** (not 401). Suggestions are cached for 6 h per conversation + last message (+ guidance text): clicking again without a new message returns the same suggestions and is not metered.

### Voice capability
`GET /communications/channels/{channel}/capabilities` returns `canSendVoice = false` when the server has no ffmpeg (Telegram/WhatsApp voice needs OGG/Opus). Hide the microphone then; a voice send would answer 422 `voice_transcoder_unavailable`.

### Other
Built-in stickers are now pre-rendered static WebP files shipped with the server (same ids, URLs and behaviour; nothing changes for the client).

| code | status | meaning |
|---|---|---|
| `conversation_read_only` | 422 | the thread has no chat/recipient to send to (see `readOnlyReason` on the conversation) |
| `voice_transcoder_unavailable` | 422 | server cannot convert the voice note (no ffmpeg) |

### Migrations
No new migration in this round. **Pending on the dev database** (apply together, in order): `AddGroupedChatNotifications` (adds `notifications.avatarStorageKey` etc.; without it every `/notifications` call fails).

## 15. Configurable sales pipelines (2026-11-09)

`Deal.Stage` (the fixed enum Lead/Qualified/Proposal/Negotiation/Won/Lost) is no longer the source of truth. A company has one or more **pipelines**, each with its own ordered **stages**. **Nothing breaks for the old client:** `stage` is still returned on every deal and `PATCH /deals/{id}/stage` still works (see "Backward compatibility").

### Pipelines and stages (`/pipelines`, module `Deals`)

Read: any user who can open Deals. Write: **Owner, Admin, Manager** only (others get `403`).

| Method + path | Body | Result |
|---|---|---|
| `GET /pipelines` | - | `PipelineDto[]` ordered by `order`; every stage carries its `dealCount` (non-archived deals). A company that has none gets the default one created on first call. |
| `POST /pipelines` | `{ name, copyStagesFromPipelineId? }` | New pipeline. Without `copyStagesFromPipelineId` it gets `New` (Open), `Won`, `Lost`. `409` on a duplicate name. |
| `PATCH /pipelines/{id}` | `{ name?, isDefault? }` | `isDefault: true` makes it the default and clears the old one. `isDefault: false` on the default is `422`: make another one the default instead. |
| `DELETE /pipelines/{id}?moveDealsToStageId=` | - | `204`. `409` for the default pipeline, and while deals remain unless `moveDealsToStageId` is a stage of **another** pipeline. |
| `POST /pipelines/{id}/stages` | `{ name, type?, defaultProbability?, color?, order? }` | Returns the whole `PipelineDto`. `order` is the insert position (default: the end). `color` is `#rrggbb`. |
| `PATCH /pipelines/{id}/stages/{stageId}` | `{ name?, type?, defaultProbability?, color? }` | Returns `PipelineDto`. Changing `type` so the pipeline has no Open, Won or Lost stage left is `409`. |
| `DELETE /pipelines/{id}/stages/{stageId}?moveDealsToStageId=` | - | Returns `PipelineDto`. `409` while deals remain unless `moveDealsToStageId` is another stage of the same pipeline; `409` if it is the last Open/Won/Lost stage. |
| `POST /pipelines/{id}/stages/reorder` | `{ stageIds: string[] }` | Must list **every** stage exactly once (`422` otherwise). Returns `PipelineDto`. |

```
PipelineDto      { id, name, isDefault, order, stages: PipelineStageDto[] }
PipelineStageDto { id, pipelineId, name, order, defaultProbability, color, type: "Open"|"Won"|"Lost", dealCount }
```

The seeded default pipeline is named `Sales` with Lead (10 %), Qualified (25 %), Proposal (50 %), Negotiation (75 %), Won (100 %), Lost (0 %).

### Moving a deal

`POST /deals/{id}/move` with `{ stageId, lostReason? }` (needs `Update` on Deals). `stageId` may belong to any pipeline of the company; then the deal changes pipeline too.

- Probability becomes the stage's `defaultProbability` (Won = 100, Lost = 0).
- **`lostReason` is required** (`422`) when the target stage has `type: "Lost"`, max 500 characters. It is stored on the deal (`lostReason`) and cleared when the deal moves out of a Lost stage.
- Moving to the stage the deal is already on is a no-op (no history row).
- Returns `DealDto`.

`GET /deals/{id}/stage-history` returns `DealStageHistoryDto[]`, newest first:
`{ id, dealId, fromStageId?, fromStageName?, toStageId, toStageName, changedById?, changedByName?, lostReason?, changedAt }`.
Stage names are snapshots, so history stays readable after a rename or delete. A new deal gets a first row with `fromStageId = null`.

### `DealDto` additions (appended, old fields unchanged)

`pipelineId`, `stageId`, `stageName`, `stageType` (`Open|Won|Lost`), `stageColor`, `lostReason`. Use `stageName`/`stageColor` to render; `stage` is only the legacy value.

`GET /deals` accepts two more filters: `pipelineId`, `stageId`. `POST /deals` accepts optional `pipelineId` and `stageId`; without them the deal lands in the default pipeline on the stage matching `stage` (default `Lead`).

### Backward compatibility

- `Deal.Stage` is still populated and kept in sync, because dashboards, reports and the AI read it. For a custom stage it is: the stage's own legacy value, else `Won`/`Lost` by type, else `Lead` for the pipeline's first Open stage and `Qualified` for any other Open stage. **Reports therefore still group by the six old names**; they do not break, but a custom stage is counted under one of them.
- `PATCH /deals/{id}/stage { stage, lostReason? }` maps the old value onto the deal's own pipeline; `422` if that pipeline has no matching stage. `lostReason` is optional here.
- CSV import/export keeps the `Stage` column and uses the default pipeline.

### Migration `AddConfigurablePipelines`

Creates `pipelines`, `pipeline_stages`, `deal_stage_history` and adds `deals.pipelineId`, `deals.stageId`, `deals.lostReason` (all nullable). In the same migration every company gets a default pipeline with the six stages and every deal gets its `pipelineId`/`stageId` from its current `stage`. `Deal.Stage` and `probability` are not touched. The data step is idempotent. New companies get the pipeline at registration.

## 16. Auto-create a Lead deal for a new contact (2026-11-09)

Optional, **off by default**, per company. Turn it on with `PATCH /settings/company { "autoCreateLeadDeals": true }` (or `PATCH /settings` with `company.autoCreateLeadDeals`); `GET /settings/company` returns `autoCreateLeadDeals` (new field appended to `CompanySettingsDto`, default `false`).

When it is on and an inbound message from an unknown sender makes the system **create a new contact** (WhatsApp, Telegram, Instagram, Email), a deal is created in the same transaction:

- `title` = `New lead: <contact name>`, `value` 0, on the **default pipeline's first open stage** (`stage` = `Lead`), with the usual first `deal_stage_history` row (`changedById = null`).
- `ownerId` is assigned **round-robin** among the company's **active users with role `Sales`**, in order of account creation; the rotation continues after the previous assignee, so users who join or leave do not reset it. No Sales user -> the deal is unassigned.
- Only for a contact created by the message. A message from an existing contact, a second message from the same contact, or a contact created by hand never creates a deal.
- Automatic leads are **not** counted against the plan's max-deals limit (there is no user request to reject), and no `DealAssigned` notification is sent to the owner.

Migration `AddAutoCreateLeadDeals` adds `company_settings.autoCreateLeadDeals` (default `false`) and `autoLeadLastOwnerId`.

## 17. Optimistic concurrency on Deal, Contact and Invoice (2026-11-09)

Two people editing the same record no longer silently overwrite each other.

- `DealDto`, `DealDetailDto`, `ContactDto`, `ContactDetailDto`, `InvoiceDto`, `InvoiceDetailDto` now carry **`rowVersion`** (an opaque string; treat it as a token, never parse it). It changes on every successful save of that record.
- Send it back on the write: `PATCH /deals/{id}`, `POST /deals/{id}/move`, `PATCH /contacts/{id}` and `PATCH /invoices/{id}` accept an optional **`rowVersion`** in the body, meaning "I edited the copy that had this version".
- If the record was saved by someone else in between: **`409`** with `{ statusCode: 409, error: "Conflict", message: { code: "record_modified", message: "This record was changed by someone else. Reload it and try again." } }`. Nothing is written. The UI should show its own translated text, reload the record and let the user redo the change.
- `rowVersion` omitted = old behaviour (last write wins). Races inside the request itself are still caught, so a plain update can also return `409 record_modified` when a webhook or another user saved the row between its read and its write; retrying works.
- `PATCH /deals/{id}/stage` takes `rowVersion` too, and the two bulk updates take a per-record map (section 18). Status changes and archive do not take one yet; they still bump the version, so a stale edit form is rejected after them.
- A malformed `rowVersion` is `422`.

Migration `AddRowVersionConcurrency` adds `rowVersion uuid` to `deals`, `contacts` and `invoices` (existing rows start with the all-zero value, which is a valid token).

## 18. Follow-ups (2026-11-09)

- **`GET /conversations?contactId=<id>`** returns only the conversations of that contact, across every channel. It combines with the other filters and with cursor paging (the cursor stays within the contact).
- **Login rate limit is per client IP** (5 per minute per IP, `RATE_LIMIT_AUTH_PER_MINUTE`), no longer one counter shared by everybody; the `429` shape is unchanged.
- **`rowVersion` on the remaining update paths.** `PATCH /deals/{id}/stage` accepts `rowVersion` (same `409 record_modified` rule). `POST /deals/bulk-update` and `POST /contacts/bulk-update` accept an optional **`rowVersions`** map `{ "<id>": "<rowVersion the client last saw>" }` next to `ids` and `patch`. A record whose version is stale is NOT written and comes back in the result as `{ id, success: false, error: "record_modified" }`; the other ids are still updated (the request itself stays `200`, so `failureCount` tells the UI how many to reload). Ids missing from the map are updated without a check, as before.

## 19. Role defaults and "agents see only their own chats" (2026-11-10)

**New default permissions for the system roles** (`SystemRoles`; migration `RoleDefaultsV2` resets Manager / Member / ReadOnly of every existing company to these; custom roles and per-user overrides are untouched). Read the effective set from `GET /users/{id}/permissions` (`permissionKeys`, e.g. `contacts.update`) and show a control only when its key is there.

| Role | Can |
|---|---|
| Owner, Admin | everything |
| Manager | contacts, deals (incl. pipelines), tasks, calendar, files, communications + every channel, invoices, templates: read/create/update/delete; AI; reads reports, products, contracts, expenses. **No** billing, API keys, roles (`rbac`), webhooks, audit |
| Member (= Sales, Support, Employee) | contacts, deals, tasks, calendar, files, communications + channels: read/create/update (**never delete**); AI; invoices and products read-only. No admin areas |
| ReadOnly | read only (plus own profile / notification settings) |

Every role also has the self-service keys: `profile.read/update`, `notifications.read/update`, `sessions.read`, `users.read`, `company.read`, `settings.read`, `organization.read`, `dashboard.read`, `analytics.read`, `categories.read`, `templates.read`.

**Agents (Sales, Support, Employee) see only the chats assigned to them plus the unassigned queue.** A conversation assigned to a colleague answers exactly like one that does not exist (`404`), in every list, search, the messages table (`/communications`) and the hub (`JoinConversation` = `false`). Owner / Admin / Manager / ReadOnly keep the branch rules as before.
- SignalR: agents are no longer in the company "all"/"branch" groups. They receive chat events (`MessageCreated`, `ConversationUpdated`, ...) only for a chat assigned to them or an unassigned one, and no legacy `newCommunication`. `PresenceChanged` still reaches everyone.
- Reassigning a chat sends `ConversationUpdated` to the previous assignee too, so their list can drop it. An agent who hands a chat to a colleague still gets `200` with the final state from `PATCH /conversations/{id}`.
- In-app "new message" notifications follow the same rule.

## 20. Invite -> code -> complete profile (2026-11-10)

- **`POST /users/invite`** body: `{ email, role?, branchId?, rbacRoleId?, name? }`. `name` is optional now (the invited person types it later; until then the email's local part is stored). `branchId` must be a branch of the company (`404 Branch not found` otherwise). `role: "Owner"` is refused (`400`).
- The invite email has a **button to `{FRONTEND_URL}/accept-invite?email=<email>`** and the **6-digit code**. The code is not in the link. It is valid **7 days** and burned after **5 wrong tries** (then `POST /auth/resend-invite-code` or the inviter's "resend" issues a new one; both reset the counter).
- `POST /auth/login-code` is unchanged; the returned `user` now has **`profileCompleted: false`** for an invited person.
- `UserDto` (login responses, `GET /users/me`, user lists) gained: `profileCompleted` (bool), `branchId`, `phone`, `birthDate` (`yyyy-MM-dd`), `address`.
- **`POST /users/me/complete-profile`** `{ name, phone, birthDate, address, password }` -> `200 UserDto` with `profileCompleted: true`. Every role may call it (self-service). Validation (`400`): name required (<= 200), phone 9-15 digits (`+`, spaces, `-`, `()` allowed), age 14-100 from `birthDate`, address required (<= 500), password >= 8. Email, role and branch cannot be changed here. A second call is `409 Profile is already completed`. Owners are notified ("Invite accepted").
- Migration `AddUserProfileOnboarding` adds `phone`, `birthDate`, `address`, `profileCompletedAt`, `inviteCodeFailedAttempts` to `users`; every existing user except those still `Invited` is marked as completed. Self-registered owners are completed at sign-up.

## 21. Deleting chats (2026-11-11)

- **`DELETE /conversations/{id}`** -> `204`. Removes the chat and its whole message history from the CRM for every user (attachments, reactions, edits, reports and the chat's bell notifications go too; stored files are deleted). Nothing is sent to the provider: the customer keeps their copy. The contact stays. The Telegram/Instagram chat link is kept, so the customer's next message opens a fresh chat. Needs `communications.delete` (Owner, Admin, Manager by default; never agents). `404` when the chat is missing or not visible to the caller (agents: a colleague's chat).
- **`POST /conversations/bulk-delete`** `{ ids: string[] }` (1-100) -> `200 { deleted, failed: string[] }`; `failed` lists ids that were missing or not visible.
- SignalR **`ConversationDeleted`** `{ conversationId }` goes to the same audience that could see the chat; remove it from lists and close it if open.
- Audit log: `conversation.deleted` with channel, contact id and message count.
