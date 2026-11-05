# Internal calls (CRM user <-> CRM user)

Audio and video calls between two users of the same company over **WebRTC**. Media goes browser-to-browser (or through the TURN
relay when a direct path is impossible); the server only does **signaling** over the existing SignalR hub and keeps the history.

**Not possible (so not built):** calling a *customer* through Telegram, Instagram or WhatsApp - none of their public bot/messaging
APIs can place or receive voice/video calls (WhatsApp Business Calling exists only for eligible business numbers in a separate
Calling API and is out of scope here).

## Flow (hub `/hubs/messaging`)
```
Caller                        Server                          Callee (all open tabs)
CallInvite(toUserId, video) -> logs Ringing, 30 s timer ----> event CallInvite {callId, fromUserId, fromName, video, timeoutSec}
                                                                CallAccept(callId) | CallReject(callId) | CallBusy(callId)
event CallAccept <-----------  Accepted                  <--- (other tabs get CallAnsweredElsewhere and stop ringing)
SdpOffer(callId, sdp) -------> relayed to the answering tab -> event SdpOffer
event SdpAnswer <------------  relayed                  <--- SdpAnswer(callId, sdp)
IceCandidate(callId, cand) <-> relayed both ways (candidate = RTCIceCandidateInit)
CallEnd(callId) (either side) -> Ended + duration ---------> event CallEnd {callId, reason, durationSec, by}
no answer in 30 s             -> Missed ------------------> event CallTimeout to both + "Missed call" notification
```
`CallInvite` answers `{ ok, callId, reason, timeoutSec }`; `reason` = `offline` | `busy` | `already_in_call` | `user_not_found` |
`cannot_call_yourself`. Offline and busy attempts are logged as missed/busy and the callee gets a *Missed call* notification.
A tab that disconnects mid-call ends it (`reason: "disconnected"`). Every relayed message is checked against the call's two
participants; nobody else ever receives it.

## ICE servers
`GET /calls/ice-servers` -> `{ iceServers: [{ urls, username?, credential? }], ttlSeconds, expiresAt }` - feed `iceServers` straight into
`new RTCPeerConnection({ iceServers })`. TURN credentials follow coturn's REST scheme (`username = "<expiry>:<userId>"`,
`credential = base64(HMAC-SHA1(TURN_SECRET, username))`), valid for 1 hour.

| setting | meaning |
|---|---|
| `STUN_URLS` | comma list, default `stun:stun.l.google.com:19302` (public STUN) |
| `TURN_URLS` | comma list, e.g. `turn:turn.example.com:3478?transport=udp,turns:turn.example.com:5349?transport=tcp` |
| `TURN_SECRET` | shared secret = coturn `--static-auth-secret`. Without it only STUN is offered |

## coturn
`docker-compose.yml` has a `coturn` service (PowerShell):
```powershell
$env:TURN_SECRET = [Convert]::ToBase64String((1..32 | ForEach-Object { Get-Random -Maximum 256 }) -as [byte[]])
$env:TURN_REALM = "turn.example.com"; $env:TURN_EXTERNAL_IP = "<your public IP>"
docker compose up -d coturn
```
then set the same `TURN_SECRET`, plus `TURN_URLS=turn:<host>:3478?transport=udp`, on the API (user-secrets or environment).
Open UDP/TCP 3478 and UDP 49160-49200 on the firewall. For calls across the internet use TLS (`turns:` on 5349 needs a certificate -
mount it and add `--tls-listening-port=5349 --cert --pkey`). Private address ranges are denied as relay peers.

## Limits
Live-call state is in memory: run one API instance, or sticky routing for the hub (the Redis backplane delivers events across
instances, but a call's two participants must be connected to the instance that created it). The durable record is `call_logs`.
`GET /calls/history?withUserId=&before=&limit=` -> `{ items: [{ id, direction: Outgoing|Incoming, otherUserId, otherUserName, video,
outcome: Answered|Missed|NoAnswer|Rejected|Busy, startedAt, answeredAt, endedAt, durationSec, endReason }], nextBefore, hasMore }`.
