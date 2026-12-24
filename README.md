# Jellyfin Single Session Share Plugin

A Jellyfin server plugin that lets users share a **single movie, episode, season, or series** via a temporary, **single-session link** — without creating a Jellyfin user account or exposing any Jellyfin API keys.

## Key Features

- **No Login Required**: Recipients watch directly in a self-contained HTML5 web player at `/SingleShare/Watch/{token}` — no Jellyfin account is created.
- **Strict Single-Session Enforcement**: The first browser/device to open the link claims an exclusive `HttpOnly` session cookie. Any second device or browser opening the same link is rejected (`409 Conflict`).
- **One-Click "Currently Watching" Share**: Automatically detects what you are currently playing on Jellyfin so you can share the movie, episode, or parent series in one click.
- **Scoped Access Only**: A share link only grants access to the exact item (or episodes within a shared season/series), its artwork, and its external `.vtt`/`.srt` subtitles. Nothing else in your Jellyfin library is reachable.
- **Automatic Expiration & Idle Timeout**: Shares expire after their configured lifetime or after a period of inactivity, and can be ended by the viewer or revoked immediately by the owner/admin.
- **Optional Passcode (PIN)**: Protect any share link with a PBKDF2-SHA256 hashed passcode before the session can be claimed.
- **Optional Downloads**: Disabled by default; administrators can enable opt-in downloads per share.

## Building

Requires the **.NET 10 SDK** (matching Jellyfin 12.4.0 / `net10.0`).

```bash
dotnet build -c Release
dotnet test
```

The compiled plugin assembly will be output to:

```text
Jellyfin.Plugin.SingleShare/bin/Release/net10.0/Jellyfin.Plugin.SingleShare.dll
```

## Installing in Jellyfin

1. Build the project in `Release` mode.
2. Create a folder in your Jellyfin plugins directory (for example, `<jellyfin-data>/plugins/SingleSessionShare_1.0.0.0/`).
3. Copy `Jellyfin.Plugin.SingleShare.dll` into that folder.
4. Restart Jellyfin.
5. Open **Dashboard → Plugins → Single Session Share** to configure defaults, and **Dashboard → Single Session Shares** to create and manage share links.

## Endpoints

### Authenticated Management API (`/SingleShare/Api/*`)
- `GET /SingleShare/Api/NowPlaying` — Lists what the authenticated user is currently watching.
- `GET /SingleShare/Api/Items/Search?query=...` — Searches accessible movies, series, seasons, and episodes.
- `POST /SingleShare/Api/Shares` — Creates a new single-session share.
- `GET /SingleShare/Api/Shares` — Lists shares (admins see all; non-admins see their own).
- `DELETE /SingleShare/Api/Shares/{shareId}` — Immediately revokes a share.

### Scoped Guest Endpoints (`/SingleShare/*`)
- `GET /SingleShare/Watch/{token}` — Self-contained HTML5 guest player page.
- `POST /SingleShare/Guest/{token}/Claim` — Claims the exclusive session (verifies optional PIN and sets `HttpOnly` cookie).
- `GET /SingleShare/Guest/{token}/Status` — Heartbeat & remaining time check.
- `POST /SingleShare/Guest/{token}/End` — Permanently ends the session.
- `GET /SingleShare/Guest/{token}/Stream/{itemId}` — HTTP Range video streaming strictly scoped to the claimed session.
- `GET /SingleShare/Guest/{token}/Artwork/{itemId}/{imageType}` — Scoped artwork proxy.
- `GET /SingleShare/Guest/{token}/Subtitles/{itemId}/{streamIndex}` — Scoped WebVTT/SRT subtitle proxy.
