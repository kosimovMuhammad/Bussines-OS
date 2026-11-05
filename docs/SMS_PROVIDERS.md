# SMS channel - providers (checked 2026-11-06)

The `Sms` channel sits behind `ISmsProviderClient` (one adapter per gateway) and a per-company `SmsAccount` with encrypted
credentials. Adding a gateway = one adapter class + one entry in `SmsProviderCatalog`.

## Candidates

| Provider | Country | Docs | Findings |
|---|---|---|---|
| **OsonSMS** (osonsms.com) | Tajikistan (Khujand; +992 numbers) | developer section of osonsms.com -> `sms-api-documentation.pdf` ("Протокол взаимодействия"); a Swagger link on the site returns 404 | Real Tajik gateway with an HTTP API. The official PDF could **not** be read automatically (compressed PDF, no text extraction available here). Protocol below is from the public community SDK (`texhub/oson-sms`, MIT), **not** verified against the official document. No delivery-report / inbound documentation found. |
| **sms.to** | International (Cyprus); advertises Tajikistan coverage | https://developers.sms.to (JavaScript-rendered; the send example is on https://sms.to) | `POST https://api.sms.to/sms/send`, `Authorization: Bearer <api key>`, JSON `{ message, to (+E.164), sender_id, callback_url }`. Request format confirmed on the provider's own page; response shape, status lookup and callback payload are not in the readable docs. |
| MegaFon Tajikistan / Tcell / Babilon-M / ZET-Mobile | Tajikistan (operators) | no public API documentation found | Corporate SMS exists but is arranged by contract; nothing to implement against. |
| smsc.tj, sms.tj | Tajikistan | sites unreachable (expired certificate / connection refused) | not usable. |

## What is implemented

* **OsonSMS adapter** (`OsonSmsClient`): `GET {OSON_SMS_SERVER | https://api.osonsms.com/sendsms_v1.php}?login&from&phone_number&msg&txn_id[&str_hash]`,
  `Authorization: Bearer <token>`; success `{ msg_id, txn_id }`; error `{ error: { code, msg, error_type } }`;
  `str_hash = SHA-256 hex("txn_id;login;from;phone_number;hash_secret")` (only when a hash secret is configured).
* **sms.to adapter** (`SmsToClient`): as above; message id read from `message_id` / `id`.
* Both are flagged `verified: false` in `GET /sms/providers`. **Before going live with OsonSMS, get the protocol PDF
  checked (or ask info@osonsms.com) for: the hash field order/separator, the HTTP method, delivery reports and sender-id rules.**
* Credentials per company: `POST /sms/accounts { provider, senderId, credentials{...} }` (Owner/Admin). Stored as one AES-GCM
  encrypted blob; only the provider's known keys are kept; never returned by the API and never logged.
* Numbers are normalized to digits with the country code (`+992 90 000 0001`, `00992...`, `900000001` -> `992900000001`;
  other countries pass if they have 11-15 digits) - `SmsPhone`, 422 `invalid_sms_number` otherwise.
* Delivery reports: `POST /webhooks/sms/{secret}` (the URL is returned as `callbackUrl` on the account and sent to gateways
  that accept one - sms.to). Tolerant parser (`message_id`/`id`/`msg_id` + `status`/`state`/`dlr_status`); status only moves forward
  (Queued/Sent -> Delivered | Failed). Emits `MessageUpdated`.
* **Inbound SMS is not implemented**: neither provider documents an inbound/MO webhook in the material available.
  If OsonSMS offers one, it plugs into `SmsService.ProcessCallbackAsync` as a second payload shape.
* Limits: text up to 1000 characters (`sms_too_long`), no attachments, no replies/reactions/stickers.
