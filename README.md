# SetuLAN for Windows 11 (`windows-datatransfer`)

Native Windows 11 C# (.NET 8) WPF companion app for **SetuLAN** (Android app `in.satishyadav.setulan`). Enables 100% offline LAN, Wi-Fi, and direct laptop-to-laptop Ethernet (APIPA `169.254.x.x`) file and folder transfers with zero internet calls.

## Projects

- **`SetuLAN.Desktop`** (`net8.0-windows`, `win-x64`, `UseWPF=true`)
  - Uses `Microsoft.AspNetCore.App` framework reference (embedded Kestrel server), `Makaretu.Dns.Multicast.New` (mDNS/DNS-SD `_setulan._tcp.`), and `QRCoder` (live offline pairing QR code).
- **`SetuLAN.Tests`** (`net8.0-windows`, xUnit)
  - Unit and end-to-end loopback Kestrel integration tests covering adapter prioritization, PIN lockout, 1-to-1 pairing, session reset, inactivity timeout, path traversal & upload filtering, HTTP Range streaming, and streaming ZIP folder downloads.

## Core Services (`SetuLAN.Desktop/Services/`)

- `NetworkAdapterService.cs` — Enumerates active IPv4 Ethernet and Wi-Fi adapters (including APIPA `169.254.x.x`), defaults to Ethernet over Wi-Fi, 100% offline.
- `MdnsDiscoveryService.cs` — Advertises and discovers `_setulan._tcp.` peers via mDNS and exposes `ObservableCollection<NearbyDevice>`.
- `SessionSecurityService.cs` — Generates cryptographically random 4-digit PINs and 256-bit tokens (`RandomNumberGenerator`), enforces strictly 1-to-1 pairing with 5-attempt / 30-second lockout (HTTP 429), maintains UUID-to-path allow-lists (no raw Windows paths exposed), supports instant `ResetSession()`, and runs a 5-minute inactivity auto-off timer reset on every chunk.
- `LocalTransferServer.cs` — Embedded Kestrel HTTP server with 64 KB chunked streaming, HTTP Range (`206`/`416`), OWASP security headers (`X-Frame-Options: DENY`, `X-Content-Type-Options: nosniff`, `Referrer-Policy: no-referrer`, strict CSP), zero-temp-file streaming `ZipArchive` folder downloads via `System.IO.Pipelines.Pipe`, sanitized multipart uploads, and a lightweight offline web portal at `/`.
- `FileSecurityHelper.cs` — File category allow-list (Photos, Videos, PDFs, APKs, ZIPs, Folders, `.txt`), explicit rejection of `.exe`, `.bat`, `.ps1`, `.vbs`, `.cmd`, filename sanitization, traversal & symlink guards, and HTTP Range parsing.
- `QrCodeService.cs` — Live QR code generation via `QRCoder`.
- `WebPortalHtml.cs` — Self-contained two-tab Download/Upload portal served at `/`.

## API Endpoints

| Method | Endpoint | Purpose |
| --- | --- | --- |
| `GET` | `/` | Lightweight offline browser portal |
| `GET` | `/api/health` | Health & version check |
| `POST` | `/api/pair` | Validates 4-digit PIN and returns session token (429 after 5 fails) |
| `POST` | `/api/logout` | Revokes active session token |
| `POST` | `/api/heartbeat` | Keeps active session alive |
| `GET` | `/api/files` | Lists shared items using UUIDs only |
| `GET` | `/api/browse/{folderId}?sub=...` | Browses inside a registered folder UUID (blocks traversal) |
| `GET` | `/api/download/{id}` | Streams allowed file with HTTP Range support (`?sub=` for folder files) |
| `GET` | `/api/download-folder/{folderId}` | Streams folder on-the-fly as ZIP (no temp disk file) |
| `POST` | `/api/upload` | Streams multipart upload with filename sanitization & type allow-list |

## CI / Building on GitHub Actions

Because builds and tests run on GitHub Actions (`.github/workflows/build-and-test.yml`), pushing to `main` automatically restores NuGet packages, builds the solution in Release mode, runs all xUnit tests, and publishes the `SetuLAN-Windows-x64` artifact on `windows-latest` with .NET 8.
