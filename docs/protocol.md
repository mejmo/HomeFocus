# HomeFocus phone sync protocol, v1

How the Android app sends usage data to HomeFocus on the PC. Everything stays on the local network: the phone pushes
batches to the PC, there is no server and no cloud. Byte-exact examples of every step are in
[protocol-vectors.json](protocol-vectors.json); an implementation should check itself against them.

## Layers

1. **TLS 1.2/1.3** to the PC's self-signed certificate. The phone does not use certificate authorities: it pins the
   SHA-256 fingerprint of the certificate (DER) it got from the QR code and refuses any other.
2. **Payload encryption** with the phone's own key, agreed while pairing. Every body except the pairing request is
   sealed with AES-256-GCM, so content stays secret and authentic even if TLS were broken or bypassed.

Primitives: P-256 ECDH, HKDF-SHA256, HMAC-SHA256, AES-256-GCM (12-byte nonce, 16-byte tag). Public keys are
uncompressed points: `04 ‖ X(32) ‖ Y(32)`, 65 bytes. The ECDH secret is the raw X coordinate (32 bytes).
`base64url` is unpadded.

## Finding the PC

- **QR code** shown by HomeFocus (Settings → Phones → Add phone):
  `homefocus://pair?v=1&h=<ipv4,...>&p=<port>&fp=<cert sha256>&c=<code>&k=<pc public key>&n=<pc name>`
  (`fp`, `c`, `k` base64url; `n` percent-encoded). The code is 16 random bytes, valid 5 minutes, 5 attempts, one use.
- **mDNS / DNS-SD**: service type `_homefocus._tcp`, instance `HomeFocus-<id>`, TXT `v=1`, `id=<8 hex>`.
  The phone remembers the `id` of its PC; addresses from the QR are the fallback.

The default port is 47616. The PC answers only private and loopback source addresses.

## Pairing

The phone makes a fresh key pair, then:

```
shared      = ECDH(phonePrivate, pcPublic)
pairingKey  = HKDF-SHA256(ikm = shared, salt = code,
                          info = "homefocus-pair-v1" ‖ pcPublic ‖ phonePublic ‖ UTF-8(deviceId), L = 32)
phoneConfirm = HMAC-SHA256(pairingKey, "confirm-c")
```

`POST /v1/pair`, `Content-Type: application/json`:

```json
{ "deviceId": "<16–64 of A-Z a-z 0-9 _ ->", "name": "Pixel 8", "pub": "<base64url phonePublic>", "confirm": "<base64url phoneConfirm>" }
```

| Status | Meaning |
|---|---|
| 200 | `{ "pcName": "...", "confirm": "<base64url>" }`. The phone must check `confirm == HMAC-SHA256(pairingKey, "confirm-s")`, then store the key. |
| 401 | Wrong proof (wrong code, other QR, changed key). Counts against the offer. |
| 403 | No open offer (closed, expired, used up). |
| 400 | Malformed request, or the id is taken by the PC. |

The code never travels over the network; the PC's public key arrives through the QR, so a machine in the middle
cannot take part. `deviceId` is chosen once by the phone (random) and kept. Pairing again replaces the key and
resets the sequence numbers.

## Sealed requests

Two keys are derived from the current key `K`, one per direction:

```
keyPhoneToPc = HKDF-Expand(K, info = "homefocus-c2s-v1", L = 32)
keyPcToPhone = HKDF-Expand(K, info = "homefocus-s2c-v1", L = 32)
```

Body format (`Content-Type: application/vnd.homefocus.sealed`):

```
version (1 byte, = 1) ‖ seq (8 bytes, big-endian) ‖ nonce (12 random bytes) ‖ ciphertext ‖ tag (16)
AAD = version ‖ seq ‖ UTF-8(deviceId) ‖ 0x00 ‖ UTF-8(method) ‖ 0x00 ‖ UTF-8(path)
```

Header `X-HF-Device: <deviceId>` names the key. `seq` starts at 1 and must grow with every request; the PC refuses
any `seq` not higher than the last one it accepted (409). The response is sealed with `keyPcToPhone`, the same
`seq`, method and path. Errors (4xx) are plain JSON `{"error": <status>}` and never sealed; 401 means the body did
not open with the device's key (or the device is unknown or unpaired) and counts towards a per-address limit.

### `POST /v1/sync`

```json
{ "records": [ { "id": "<1–64 of A-Z a-z 0-9 _ ->", "app": "com.whatsapp", "name": "WhatsApp",
                 "start": 1765270000000, "end": 1765270420000 } ] }
```

Times are Unix milliseconds (UTC). One record is one stretch of one app in the foreground. At most 5000 records.
A record is skipped when `app` is not a package name, `end ≤ start`, it is longer than 24 h, ends more than
5 minutes in the future or starts more than 90 days ago. Sending a record again is harmless (same `id`), and a
record may be resent with a later `end` while it is still growing.

Response: `{ "accepted": n, "rejected": n, "maxEnd": <ms>, "serverTime": <ms> }`. The phone keeps records until a
response confirms them; `serverTime` lets it warn about a wrong clock.

### `POST /v1/rekey`

Every 30 days the phone replaces the key. Request `{ "pub": "<base64url new phone public key>" }`, response
`{ "pub": "<base64url new PC public key>" }`, both sealed with the current key. Then:

```
nextKey = HKDF-SHA256(ikm = ECDH(new keys), salt = K, info = "homefocus-rekey-v1" ‖ pcPublic ‖ phonePublic, L = 32)
```

The PC accepts the old key until the first request sealed with the new one, so a lost response does no harm:
the phone simply repeats the exchange with the old key.

### `DELETE /v1/device`

Body: a sealed `{}`. Unpairs the phone; its key is deleted, the history it sent stays.

## Storage

- PC: keys encrypted with DPAPI (current Windows user) in the HomeFocus database; certificate in
  `%LOCALAPPDATA%\HomeFocus\sync-cert.bin`, also DPAPI-protected.
- Phone: the key wrapped by a non-exportable Android Keystore key and excluded from backups.
