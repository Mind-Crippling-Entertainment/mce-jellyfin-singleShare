# Jellyfin Single Session Share Plugin

A Jellyfin server plugin that lets users share a **single movie, episode, season, or series** via a temporary, **single-session link** — without creating a Jellyfin user account or exposing any Jellyfin API keys.

## Key Features

- **Share Directly from Browse Lists & Video Player**: Authorized users get native Share buttons directly on library browse cards, episode lists, item context menus, detail pages, and inside the video player controls (including fullscreen playback) — with an admin setting to grant access to all users or specific Jellyfin users.
- **Shareable Anywhere (Even When Created on LAN)**: Automatically resolves a publicly reachable share URL from plugin settings, Jellyfin's Published Server URI / Networking config, reverse-proxy headers, or automatic public IP detection — so shares created on a local network can be opened by anyone.
- **No Login Required**: Recipients watch directly in a self-contained HTML5 web player at `/SingleShare/Watch/{token}` — no Jellyfin account is created.
- **Strict Single-Session Enforcement**: The first browser/device to open the link claims an exclusive `HttpOnly` session cookie. Any second device or browser opening the same link is rejected (`409 Conflict`).
- **One-Click "Currently Watching" Share**: Automatically detects what you are currently playing on Jellyfin so you can share the movie, episode, or parent series in one click.
- **Scoped Access Only**: A share link only grants access to the exact item (or episodes within a shared season/series), its artwork, and its external `.vtt`/`.srt` subtitles. Nothing else in your Jellyfin library is reachable.
- **Automatic Expiration & Idle Timeout**: Shares expire after their configured lifetime or after a period of inactivity, and can be ended by the viewer or revoked immediately by the owner/admin.
- **Optional Passcode (PIN)**: Protect any share link with a PBKDF2-SHA256 hashed passcode before the session can be claimed.
- **Optional Downloads**: Disabled by default; administrators can enable opt-in downloads per share.

## Building & Releasing

Requires the **.NET 10 SDK** (matching Jellyfin 12.4.0 / `net10.0`).

```bash
dotnet build -c Release
dotnet test
```

The compiled plugin assembly will be output to:

```text
Jellyfin.Plugin.SingleShare/bin/Release/net10.0/Jellyfin.Plugin.SingleShare.dll
```

### Automated Packaging & `manifest.json`

`build.yaml` is the single source of truth for the plugin version, `targetAbi`, metadata, and changelog. Whenever you compile in `Release` configuration (`dotnet build -c Release`), MSBuild (`build/UpdateManifest.targets`) automatically:

1. Syncs `<Version>`, `<AssemblyVersion>`, and `<FileVersion>` from `build.yaml` (overrideable with `-p:Version=x.y.z.w`).
2. Packages `dist/SingleSessionShare_<version>.zip` containing the compiled plugin DLL(s) and `meta.json`.
3. Computes the MD5 checksum of the `.zip` archive.
4. Creates or updates `manifest.json` at the repository root (updating an existing version entry in place or prepending new versions in descending order while preserving older releases).

To publish a new release:
1. Update `version` and `changelog` in `build.yaml`.
2. Run `dotnet build -c Release`.
3. Commit the updated `build.yaml` and `manifest.json`, create a GitHub Release tagged `<version>`, and upload `dist/SingleSessionShare_<version>.zip`.

> To skip manifest generation on a Release build, pass `-p:UpdateManifest=false`. To force it on a Debug build, pass `-p:UpdateManifest=true`.

## Installing in Jellyfin

### Option 1: Jellyfin Plugin Repository (Recommended)
1. Open **Dashboard → Plugins → Repositories** and add:
   `https://raw.githubusercontent.com/Mind-Crippling-Entertainment/mce-jellyfin-singleShare/master/manifest.json`
2. Open **Catalog**, find **Single Session Share**, and install it.
3. Restart Jellyfin.

### Option 2: Manual Install
1. Build the project in `Release` mode (or download `SingleSessionShare_<version>.zip` from Releases).
2. Extract the archive into `<jellyfin-data>/plugins/SingleSessionShare_<version>/`.
3. Restart Jellyfin.
4. Open **Dashboard → Plugins → Single Session Share** to configure defaults, and **Dashboard → Single Session Shares** to create and manage share links.

## Endpoints

### Authenticated Management API (`/SingleShare/Api/*`)
- `GET /SingleShare/Api/Permissions` — Returns the current user's share permissions and UI integration flags.
- `GET /SingleShare/Api/Users/{userId}/Permission` — Gets a specific user's share permission (admin only, used by the User Editor checkbox).
- `PUT /SingleShare/Api/Users/{userId}/Permission` — Grants or revokes share permission for an existing user (admin only).
- `GET /SingleShare/Api/ServerInfo` — Returns the resolved public share base URL, resolution source, and remote-access status.
- `GET /SingleShare/Api/NowPlaying` — Lists what the authenticated user is currently watching.
- `GET /SingleShare/Api/Items/Search?query=...` — Searches accessible movies, series, seasons, and episodes.
- `POST /SingleShare/Api/Shares` — Creates a new single-session share.
- `GET /SingleShare/Api/Shares` — Lists shares (admins see all; non-admins see their own).
- `DELETE /SingleShare/Api/Shares/{shareId}` — Immediately revokes a share.

### Scoped Guest Endpoints (`/SingleShare/*`)
- `GET /SingleShare/Web/client.js` — Jellyfin Web UI enhancement script (automatically injected into `/web/index.html`).
- `GET /SingleShare/Watch/{token}` — Self-contained HTML5 guest player page.
- `POST /SingleShare/Guest/{token}/Claim` — Claims the exclusive session (verifies optional PIN and sets `HttpOnly` cookie).
- `GET /SingleShare/Guest/{token}/Status` — Heartbeat & remaining time check.
- `POST /SingleShare/Guest/{token}/End` — Permanently ends the session.
- `GET /SingleShare/Guest/{token}/Stream/{itemId}` — HTTP Range video streaming strictly scoped to the claimed session.
- `GET /SingleShare/Guest/{token}/Artwork/{itemId}/{imageType}` — Scoped artwork proxy.
- `GET /SingleShare/Guest/{token}/Subtitles/{itemId}/{streamIndex}` — Scoped WebVTT/SRT subtitle proxy.
