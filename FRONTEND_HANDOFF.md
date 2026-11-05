# Frontend handoff - Telegram-style chat

Machine-readable contract: [`swagger.json`](swagger.json) (regenerated after every backend part).
This file explains the chat-specific behaviour the schema cannot. Sections are marked with the backend part
that introduced them; **nothing in an earlier section is removed when a later part lands** (old send
endpoints keep working).

> **Deploy order:** the new endpoints need these EF migrations applied to the database first:
> `InstagramUniqueActiveOnly`, `TelegramChatLinkPerBot`, `MakeConversationIdRequired`, `AddContactProfileFields`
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
