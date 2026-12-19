<!-- readme:header-start -->
<!-- ha-marketplace:exclude-start -->
<p align="center">
  <img src="https://capsule-render.vercel.app/api?type=waving&color=aa5cc3&height=200&section=header&text=emby-jellyfin&fontSize=44&fontColor=ffffff&fontAlignY=40&desc=Jellyfin%20plugin%20for%20Emby%20Server%20federation%2C%20metadata%20mirroring%2C%20stream%20bridging%2C%20and%20Se...&descAlignY=68&descSize=18" alt="emby-jellyfin Banner" width="100%">
</p>
<!-- ha-marketplace:exclude-end -->

# emby-jellyfin

<!-- ha-marketplace:exclude-start -->
[![CI](https://github.com/FaserF/emby-jellyfin/actions/workflows/ci.yml/badge.svg)](https://github.com/FaserF/emby-jellyfin/actions/workflows/ci.yml)
[![GitHub Release](https://img.shields.io/github/v/release/FaserF/emby-jellyfin?style=flat-square)](https://github.com/FaserF/emby-jellyfin/releases)
[![License](https://img.shields.io/github/license/FaserF/emby-jellyfin.svg?style=flat-square)](LICENSE)
[![Hermes Agent](https://img.shields.io/badge/managed_by-Hermes_Fleet_AI-blue.svg)](https://github.com/apps/faserf-hermes-agent)
[![Documentation](https://img.shields.io/badge/docs-Astro_Starlight-blue.svg?style=flat-square)](https://faserf.github.io/emby-jellyfin/)
<!-- ha-marketplace:exclude-end -->

Jellyfin plugin for Emby Server federation, metadata mirroring, stream bridging, and Seerr duplicate request guards

## 🧭 Quick Links

| | | | |
| :--- | :--- | :--- | :--- |
| [📖 Docs](https://faserf.github.io/emby-jellyfin/) | [✨ Features](#-features) | [📦 Installation](#-installation) | [🐛 Issues](https://github.com/FaserF/emby-jellyfin/issues) |
| [🛡️ Security](SECURITY.md) | [🤝 Contributing](#-contributing) | [❤️ Support](#-support-this-project) | [📄 License](#-license) |
<!-- readme:header-end -->

<!-- readme:docs-start -->
## 📖 Documentation & Guides

> Browse the interactive documentation UI at **[https://faserf.github.io/emby-jellyfin/](https://faserf.github.io/emby-jellyfin/)** — featuring full-text search, dark/light mode, configuration guides, and FAQ.

[🛡️ Security](https://faserf.github.io/emby-jellyfin/security/)
<!-- readme:docs-end -->

<!-- readme:custom-start -->
<div align="center">

# 🎬 Jellyfin Emby Federation & Bridge Plugin (`Jellyfin.Plugin.Emby`)

**Emby, Jellyfin & Silo Server Federation, Metadata Sync, and Stream Bridge for Jellyfin 10.10+ & 12.x**

*Integrates remote Emby, Jellyfin, and Silo (`/api/v2`) media servers into Jellyfin with automatic server-type detection, per-server dedicated libraries, library include/exclude filtering, 1:1 metadata mirroring, `.strm` direct-play or proxied streaming, Quick Connect pairing, poster & offline-status badges, multi-quality stream selection, configurable API rate-limiting, external web links, and a Seerr / Sonarr / Radarr duplicate request guard.*

</div>

---

## ⚡ Quick Setup (3-Minute Guide)

1. **Open Plugin Settings**: In Jellyfin Dashboard → **Plugins** → **Emby Federation & Bridge**.
2. **Connect Remote Emby Server (Step 1)**: Enter your **Emby Server URL**, **Username**, and **Password**, then click **🔍 Test & Save Connection**. The **Live Readiness Checklist** confirms connection, storage path, and synced catalog counts.
3. **Map Users (Step 2, Optional)**: Link individual Jellyfin users to their Emby accounts in **Step 2 — Multi-User Account Mapping** (or leave **Allow unlinked Jellyfin users** enabled to use the primary account).
4. **Sync**: Click **⚡ Sync Emby Library Now** and expand the **Advanced** sections below only if you need to customize library merging, rate limits, or Seerr Guard.

---

## 📖 Table of Contents

1. [Overview & Core Philosophy](#-overview--core-philosophy)
2. [System Architecture](#-system-architecture)
3. [Key Features Breakdown](#-key-features-breakdown)
   - [1. 1:1 Complete Metadata Mirroring (Actors, Directors, Writers, Studios, Chapters)](#1-11-complete-metadata-mirroring)
   - [2. Dynamic Multi-Version Quality, Audio Track & Subtitle Selection](#2-dynamic-multi-version-quality-audio-track--subtitle-selection)
   - [3. Native "Emby Web" Direct Link Button (`IExternalUrlProvider`)](#3-native-emby-web-direct-link-button)
   - [4. Remote Emby Server Protection & Rate-Limiting](#4-remote-emby-server-protection--rate-limiting)
   - [5. Zero-Buffer Direct Play & Stream Proxy Engine](#5-zero-buffer-direct-play--stream-proxy-engine)
   - [6. Intelligent Seerr / Jellyseerr / Overseerr Request Guard](#6-intelligent-seerr--jellyseerr--overseerr-request-guard)
   - [7. Bi-Directional Watch Progress & Favorite Synchronization](#7-bi-directional-watch-progress--favorite-synchronization)
   - [8. Item Blacklist & `.embyignore` Protection](#8-item-blacklist--embyignore-protection)
   - [9. Dedicated or Merged Libraries with Auto-Provisioned Artwork](#9-dedicated-or-merged-libraries-with-auto-provisioned-artwork)
   - [10. Multi-User Account Mapping & Anonymous Fallback](#10-multi-user-account-mapping--anonymous-fallback)
   - [11. Multi-Server Federation, Full-Download Queue & StreamHub Parity](#11-multi-server-federation-full-download-queue--streamhub-parity)
4. [Complete Configuration Reference (`PluginConfiguration`)](#-complete-configuration-reference-pluginconfiguration)
5. [Native Jellyfin Providers, Channels & Services](#-native-jellyfin-providers-channels--services)
6. [Scheduled Tasks Reference](#-scheduled-tasks-reference)
7. [REST API Endpoints Reference (`/api/embyPlugin/*`)](#-rest-api-endpoints-reference-apiembyplugin)
8. [On-Disk Directory & Metadata Structure](#-on-disk-directory--metadata-structure)
9. [Installation & Deployment](#-installation--deployment)
10. [Troubleshooting & Diagnostics](#-troubleshooting--diagnostics)

---

## 🌟 Overview & Core Philosophy

Because Jellyfin originally forked from Emby 3.5.2, both media servers share an identical core data model and NFO metadata standard. However, existing federation solutions either duplicate heavy video files to local disk, fail to pass through audio and subtitle options, or trigger aggressive library scans that overload remote peer servers.

**`Jellyfin.Plugin.Emby`** bridges this gap by acting as a native federation layer:

- **Zero Local Disk Space:** Movies and TV episodes are saved as lightweight pointer `.strm` files and `.nfo` metadata sidecars (`<10 KB` per item). Media bytes are streamed on-demand.
- **1:1 Metadata Fidelity:** Automatically mirrors actors with roles and headshots, directors, writers, producers, studios, genres, tags, taglines, ratings, premiered dates, and chapter markers directly from Emby into Jellyfin.
- **Remote Server Protection:** Employs incremental synchronization via `MinDateLastSaved`, configurable sync intervals (`SyncIntervalHours`), and millisecond request throttling (`ApiRequestDelayMs`) to keep bandwidth and CPU usage on the remote Emby server near zero.
- **Multi-Version & Quality Selection:** Inspects remote container streams and dynamically populates Jellyfin's video quality picker (4K, 1080p, 720p), language-specific audio streams (e.g., German DTS 5.1 vs. English Stereo), and text subtitles (SRT/VTT).
- **Proactive Request Protection:** When users request media in Jellyseerr or Suggestarr, the plugin intercepts the webhook, checks Emby availability, cancels unnecessary downloads, and links directly to the existing stream.

---

## 🏗 System Architecture

```mermaid
flowchart TD
    subgraph Clients["Jellyfin Clients (Web, TV, Mobile, Desktop)"]
        WEB["🌐 Jellyfin Web SPA + embyPlugin.js"]
        ATV["📺 Jellyfin Android TV / Fire TV"]
        MOB["📱 Mobile (Findroid, Swiftfin, iOS)"]
    end

    subgraph Core["Jellyfin Server (Jellyfin.Plugin.Emby)"]
        STARTUP["🚀 EmbyStartupService\n(Provisions Libraries, Deploys Artwork, Injects JS)"]
        CTRL["🔌 EmbyPluginController\n(/api/embyPlugin/*)"]
        MSP["🎞️ EmbyMediaSourceProvider\n(Multi-Version & Stream Quality Resolver)"]
        EXT_URL["🔗 EmbyExternalUrlProvider\n(Native 'Emby Web' Action Link)"]
        SYNC_LIB["⏱️ SyncEmbyLibraryTask\n(Incremental 1:1 NFO & .strm Generator)"]
        SYNC_WH["🔄 SyncEmbyWatchHistoryTask\n(Bi-Directional Watched & Resume State)"]
        SEERR_GUARD["🛡️ Seerr Request Interceptor\n(Auto-Decline & Arr Cleanup)"]
    end

    subgraph EmbyServer["Remote Peer Server (Emby / Jellyfin / Silo)"]
        EMBY_API["🟢 Remote REST API\n(Emby /emby/*, Jellyfin /*, Silo /api/v2/*)"]
        EMBY_STREAM["⚡ Stream Delivery\n(Direct Play or Auth-Proxied /api/v2/stream)"]
        EMBY_WEB["💻 Remote Web Client\n(/web/... or /item/{id})"]
    end

    subgraph ArrStack["Request Stack"]
        SEERR["🛎️ Jellyseerr / Overseerr / Suggestarr"]
        ARR["📦 Sonarr & Radarr"]
    end

    WEB & ATV & MOB --> CTRL & MSP & EXT_URL
    STARTUP --> SYNC_LIB
    SYNC_LIB --> EMBY_API
    MSP --> EMBY_API
    EXT_URL --> EMBY_WEB
    WEB & ATV & MOB -. Direct Play .-> EMBY_STREAM
    SEERR -. Webhook .-> CTRL
    CTRL --> SEERR_GUARD
    SEERR_GUARD --> ARR
```

---

## 🚀 Key Features Breakdown

### 1. 1:1 Complete Metadata Mirroring

Because Jellyfin natively inherits Emby's XML/NFO parsing structure, `SyncEmbyLibraryTask` mirrors every available metadata field 1:1:

| Field | NFO XML Tag | Description |
| :--- | :--- | :--- |
| **Cast & Crew** | `<actor><name>, <role>, <thumb>` | All actors, characters, and high-res headshot URLs. |
| **Directors** | `<director>` | Full directing credits. |
| **Writers & Producers** | `<writer>`, `<producer>` | Screenplay, writing, and production credits. |
| **Studios & Networks** | `<studio>` | Production companies and broadcast networks. |
| **Tags & Taglines** | `<tag>`, `<tagline>` | Mood tags, user tags, and official taglines. |
| **Ratings & Certifications** | `<rating>`, `<criticrating>`, `<mpaa>` | Community score, critic score, and age rating (FSK, MPAA). |
| **Chapters** | `<chapters><chapter>` | Chapter timestamps and chapter titles. |
| **Stream Details** | `<fileinfo><streamdetails>` | Codec (`h264`, `hevc`), width, height, aspect ratio, audio channels, and languages. |
| **External Links** | `<website>`, `<homepage>` | Clickable links to the remote Emby Web item. |

---

### 2. Dynamic Multi-Version Quality, Audio Track & Subtitle Selection

`EmbyMediaSourceProvider` dynamically queries the remote Emby server at playback time:

- **Multi-Version Resolution:** Supports items with multiple files (e.g. 4K UHD Remux, 1080p, 720p).
- **Audio Stream Picker:** Exposes all audio container streams with accurate channel counts (Stereo 2.0, 5.1 Surround, 7.1 TrueHD), codec tags, and language metadata.
- **External Subtitles:** Delivers text subtitles (SRT, VTT) directly to Jellyfin clients via zero-latency HTTP streaming URLs.

---

### 3. Native "Emby Web" Direct Link Button

`EmbyExternalUrlProvider` implements Jellyfin's native `IExternalUrlProvider` interface. For any federated item:

- A prominent **Emby Web** button appears in the **Links** section of the Jellyfin Web and Mobile detail views.
- Clicking the link opens the item directly in the remote Emby web client (`https://emby.example.com/web/index.html#!/item?id=...`).

---

### 4. Remote Emby Server Protection & Rate-Limiting

Designed specifically for sensitive peer servers, the plugin includes multi-tiered rate limiting:

- **`EnableIncrementalSync`**: Queries Emby using `MinDateLastSaved`. Only items created or modified since the last synchronization are fetched.
- **`SyncIntervalHours`**: Configurable sync interval (e.g. every 24 hours) to prevent frequent polling.
- **`ApiRequestDelayMs`**: Enforces a configurable millisecond sleep (default: `50ms`) between API requests to prevent triggering rate-limiters or web application firewalls.
- **Timestamp Tracking**: Records `LastSyncUtc` and `LastSyncItemCount` directly in the plugin configuration.

---

### 5. Zero-Buffer Direct Play & Stream Proxy Engine

- **Direct URLs (`UseDirectEmbyStreamUrls = true`):** Clients connect directly to Emby (`/emby/Videos/{id}/stream?static=true&api_key=...`). Traffic completely bypasses the Jellyfin server host, saving host bandwidth and CPU.
- **HTTP Range Proxy (`/api/embyPlugin/stream/{id}`):** When direct access is disabled or clients are outside the network, Jellyfin proxies the stream with full `206 Partial Content` Range headers for instant seeking.

---

### 6. Intelligent Seerr / Jellyseerr / Overseerr Request Guard

Prevents duplicate downloads and saves local disk storage:

1. Jellyseerr forwards media request webhooks to `/api/embyPlugin/webhook/seerr`.
2. The plugin checks the remote Emby server via TMDb or TVDb ID.
3. If already available, the request is automatically **declined/canceled in Seerr** with a direct link to the Emby stream.
4. If configured, pending tasks in **Sonarr** or **Radarr** are cleaned up automatically without deleting existing files.

---

### 7. Bi-Directional Watch Progress & Favorite Synchronization

- **Jellyfin $\rightarrow$ Emby:** Listening to `ISessionManager.PlaybackStopped` and `IUserDataManager.UserDataSaved` marks items as watched, updates playback checkpoints, and synchronizes favorites (`♥️`) on Emby in real-time.
- **Emby $\rightarrow$ Jellyfin:** The `SyncEmbyWatchHistoryTask` background job periodically syncs watched items and playback ticks back into Jellyfin user profiles.

---

### 8. Item Blacklist & `.embyignore` Protection

Permanently prevent unrequested or unwanted items from being synchronized:

- **Host `.embyignore` File:** Place a `.embyignore` file inside your storage path (e.g. `/data/emby/.embyignore`). Supports TMDb IDs, Emby IDs, or titles.
- **Dashboard Blacklist:** Enter comma-separated TMDb IDs in the plugin settings (`ExcludedTmdbIds`).

---

### 9. Dedicated or Merged Libraries with Auto-Provisioned Artwork

- **Dedicated Mode:** Automatically creates clean **Filme (Emby)** and **Serien (Emby)** virtual folders optimized for fast scanning (disabling redundant chapter/trickplay extractors).
- **Merged Mode:** Automatically mounts `/data/emby/movies` and `/data/emby/tv` into existing `Filme` and `Serien` folders.
- **Artwork Auto-Deployment:** Automatically deploys bundled, high-resolution library posters, backdrops, logos, banners, and thumbnails from `Artwork/` to the media roots and Jellyfin display cache.

---

### 10. Multi-User Account Mapping & Anonymous Fallback

- **Multi-User Isolation:** Map individual Jellyfin users to their own personal Emby credentials (`EmbyUserAccountEntry`) for personalized playhead progress.
- **Public Fallback:** Unlinked Jellyfin users can either fall back to the shared/primary Emby account (`EnablePublicFallbackForUnlinkedUsers = true`) or be restricted completely.

### 11. Multi-Server Federation, Full-Download Queue & StreamHub Parity

- **Multi-Emby-Server Profiles (`EmbyServerProfile`):** Connect multiple remote Emby servers with priority ordering, duplicate resolution, and multi-server stream aggregation in `EmbyMediaSourceProvider` and Seerr Guard.
- **Configurable `Strm` vs. `FullDownload` Mode (`EmbyTransferService`):** Keep `.strm` pointers as the default or switch globally/per-server to resumable HTTP `206 Partial Content` local downloads (`.part` resume, atomic rename, automatic `.strm` cleanup).
- **Intro / Outro / Recap Segments (`EmbyMediaSegmentProvider`):** Maps Emby `Chapters` / `MarkerType` (`IntroStart`, `IntroEnd`, `CreditsStart`, `Recap`) and `.nfo` markers to native Jellyfin `IMediaSegmentProvider` + `IChapterRepository`.
- **Newznab & SABnzbd Arr Bridge (`EmbyArrBridgeController`):** Exposes `/api/embyPlugin/Newznab` and `/api/embyPlugin/Sabnzbd/api` for Prowlarr, Sonarr, and Radarr.
- **Cloud / Rclone → `.strm` Migration (`EmbyRcloneMigrationService`):** Dry-run quality comparison (`WarnBetterQuality` for 4K/Remux/lossless audio), report inspection, and confirmed replacement.
- **Storage Path Resolver & Inline `Season 00` Specials:** `/proc/mounts` remote/union mount detection with optional local NVMe symlink offloading (`EmbyStoragePathResolver`) and `<airsbefore_season>` / `<airsbefore_episode>` / `<airsafter_season>` NFO tags.

---

## ⚙️ Complete Configuration Reference (`PluginConfiguration`)

| Property | Type | Default | Description |
| :--- | :--- | :--- | :--- |
| **`EmbyServerUrl`** | `string` | `""` | Base URL of the remote Emby server (e.g. `https://stream.example.com`). |
| **`EmbyUsername`** | `string` | `""` | Primary Emby username used for administrative synchronization. |
| **`EmbyPassword`** | `string` | `""` | Primary Emby user password (exchanged for API token). |
| **`EmbyApiKey`** | `string` | `""` | Emby User Access Token (auto-generated or configured). |
| **`EmbyUserId`** | `string` | `""` | Emby User GUID for watch state queries. |
| **`EmbyServerId`** | `string` | `""` | Unique Server Identifier of the peer Emby server. |
| **`EnableLibraryFederation`** | `bool` | `true` | Master switch for `.strm` and `.nfo` filesystem synchronization. |
| **`EnableMoviesFederation`** | `bool` | `true` | Synchronize movies catalog into `/data/emby/movies`. |
| **`EnableSeriesFederation`** | `bool` | `true` | Synchronize TV series & episodes into `/data/emby/tv`. |
| **`AttachToExistingLibraries`** | `bool` | `false` | Merge Emby paths into existing default `Filme` / `Serien` libraries. |
| **`CreateDedicatedEmbyLibraries`** | `bool` | `true` | Create dedicated `Filme (Emby)` and `Serien (Emby)` libraries. |
| **`TargetMoviesLibraryName`** | `string` | `"Filme (Emby)"` | Target Jellyfin library name for movies. |
| **`TargetSeriesLibraryName`** | `string` | `"Serien (Emby)"` | Target Jellyfin library name for TV shows. |
| **`StrmLibraryPath`** | `string` | `"/data/emby"` | On-disk root directory for `.strm` and `.nfo` files. |
| **`UseDirectEmbyStreamUrls`** | `bool` | `true` | Stream directly from Emby API instead of proxying through Jellyfin. |
| **`EnablePlayheadSync`** | `bool` | `false` | Enable bi-directional playback checkpoint and played state sync. |
| **`EnableFavoriteSync`** | `bool` | `false` | Enable bi-directional favorite (`♥️`) synchronization. |
| **`FetchArtworkFromEmby`** | `bool` | `true` | Extract primary posters and backdrops directly from Emby. |
| **`EnableSeerrRequestGuard`** | `bool` | `true` | Intercept Seerr requests for media already available on Emby. |
| **`SeerrUrl`** | `string` | `"http://jellyseerr:5055"` | URL to Jellyseerr / Overseerr instance for request cancellation. |
| **`SeerrApiKey`** | `string` | `""` | Seerr API Key with administrative permissions. |
| **`SonarrUrl` / `RadarrUrl`** | `string` | `""` | URLs to Sonarr and Radarr instances. |
| **`SonarrApiKey` / `RadarrApiKey`** | `string` | `""` | API keys to clean up pending Arr monitoring entries. |
| **`ExcludedTmdbIds`** | `string` | `""` | Comma-separated TMDb IDs to permanently blacklist from syncing. |
| **`SyncIntervalHours`** | `int` | `24` | Default scheduled interval in hours between full library synchronizations. |
| **`EnableIncrementalSync`** | `bool` | `true` | Fetch only items modified since `LastSyncUtc` (`MinDateLastSaved`). |
| **`ApiRequestDelayMs`** | `int` | `50` | Milliseconds to pause between remote Emby API calls. |
| **`LastSyncUtc`** | `DateTime?` | `null` | Timestamp of the last successful synchronization. |
| **`LastSyncItemCount`** | `int` | `0` | Count of media items checked during the last sync. |
| **`EnablePublicFallbackForUnlinkedUsers`** | `bool` | `true` | Allow unlinked Jellyfin users to stream via the shared Emby account. |
| **`PrimaryJellyfinUser`** | `string` | `""` | Jellyfin username bound to the primary Emby credentials. |

---

## 🧩 Native Jellyfin Providers, Channels & Services

| Service / Provider | Interface | Purpose |
| :--- | :--- | :--- |
| **`EmbyStartupService`** | `IHostedService` | Bootstraps configuration from environment variables or seed files, injects UI script, provisions libraries, and listens to playback events. |
| **`EmbyMediaSourceProvider`** | `IMediaSourceProvider` | Dynamically resolves container versions, video bitrates/resolutions, audio tracks, and external subtitles for playback. |
| **`EmbyExternalUrlProvider`** | `IExternalUrlProvider` | Adds the official "Emby Web" link button in item details. |
| **`EmbyImageProvider`** | `IRemoteImageProvider` | Serves remote posters, backdrops, and banners from Emby without saving image files to disk. |
| **`EmbyMovieExternalId`** | `IExternalId` | Registers the `EmbyItemId` provider identifier for movies. |
| **`EmbySeriesExternalId`** | `IExternalId` | Registers the `EmbyItemId` provider identifier for series. |
| **`EmbyEpisodeExternalId`** | `IExternalId` | Registers the `EmbyItemId` provider identifier for episodes. |

---

## ⏱️ Scheduled Tasks Reference

| Task Name | Task Key | Default Trigger | Description |
| :--- | :--- | :--- | :--- |
| **Federate Emby Media Library** | `SyncEmbyLibraryTask` | Every 24 hours (configurable via `SyncIntervalHours`) | Scans remote Emby catalog incrementally, writes `.strm` pointers, generates 1:1 `.nfo` files, and triggers a Jellyfin library refresh. |
| **Sync Emby Watch Progress & Favorites** | `SyncEmbyWatchHistoryTask` | Every 1 hour | Pulls watched state, resume ticks, and favorites from Emby into linked Jellyfin user profiles. |

---

## 🔌 REST API Endpoints Reference (`/api/embyPlugin/*`)

| Endpoint | Method | Auth | Description |
| :--- | :---: | :---: | :--- |
| **`/api/embyPlugin/Script`** | `GET` | Anonymous | Serves the injected `embyPlugin.js` frontend client modal. |
| **`/api/embyPlugin/status`** | `GET` | Anonymous | Returns active connection state, sync counts, and library paths. |
| **`/api/embyPlugin/auth/test`** | `POST` | Anonymous | Tests and authenticates credentials with the remote Emby server. |
| **`/api/embyPlugin/sync`** | `POST` | Anonymous | Manually triggers an immediate incremental library federation sync. |
| **`/api/embyPlugin/search`** | `GET` | Anonymous | Searches the remote Emby catalog by keyword (supports `type=movie` or `series`). |
| **`/api/embyPlugin/check-availability`** | `GET` | Anonymous | Checks if a TMDb, TVDb, or IMDb ID exists on the remote Emby server. |
| **`/api/embyPlugin/webhook/seerr`** | `POST` | Anonymous | Webhook receiver for Jellyseerr / Overseerr media requests. |
| **`/api/embyPlugin/stream/{id}`** | `GET` | Anonymous | HTTP Range streaming proxy with direct stream redirection fallback. |
| **`/api/embyPlugin/servers`** | `GET` / `POST` | Admin | Lists or updates multi-server `EmbyServerProfile` entries (`Emby`/`Jellyfin`, `Dedicated`/`Shared` libraries) and download settings. |
| **`/api/embyPlugin/servers/status`** | `GET` | Anonymous | Returns online/offline health, server type, badge name, and sync/auth timestamps for all profiles (`?check=true` for live ping). |
| **`/api/embyPlugin/quickconnect/{initiate,finish}`** | `POST` | Admin | Initiates and completes passwordless Jellyfin Quick Connect pairing for a remote server profile. |
| **`/api/embyPlugin/calendar`** | `GET` | Anonymous | Aggregates upcoming episodes across all online remote Emby/Jellyfin server profiles. |
| **`/api/embyPlugin/transfers`** | `GET` | Admin | Lists active, queued, completed, and failed full-download transfer jobs. |
| **`/api/embyPlugin/transfers/enqueue`** | `POST` | Admin | Enqueues an on-demand resumable HTTP Range download for an Emby item. |
| **`/api/embyPlugin/Newznab`** | `GET` | `ArrApiKey` | Newznab XML/RSS indexer endpoint (`caps`, `search`, `tvsearch`, `movie`, `get`). |
| **`/api/embyPlugin/Sabnzbd/api`** | `GET` / `POST` | `ArrApiKey` | SABnzbd download-client emulation (`version`, `auth`, `addfile`, `queue`, `history`). |
| **`/api/embyPlugin/Migration/{DryRun,Report,Execute}`** | `POST` / `GET` | Admin | Cloud/Rclone to `.strm` dry-run analysis and confirmed migration workflow. |

---

## 📂 On-Disk Directory & Metadata Structure

```text
/data/emby/
├── .embyignore                                      # Item exclusion blacklist
├── profiles/<slug>/                                 # Per-server dedicated libraries (e.g. blessed-media)
│   ├── movies/                                      # Dedicated Movies library: Filme (<Name>)
│   └── tv/                                          # Dedicated TV library: Serien (<Name>)
├── movies/
│   ├── poster.png                                   # Auto-provisioned library poster
│   ├── backdrop.png                                 # Auto-provisioned library backdrop
│   └── Inception (2010) [tmdbid-27205]/
│       ├── Inception (2010) [tmdbid-27205].strm     # Stream pointer (direct play URL)
│       └── Inception (2010) [tmdbid-27205].nfo      # 1:1 NFO metadata sidecar
└── tv/
    ├── poster.png
    ├── backdrop.png
    └── Breaking Bad (2008) [tvdbid-81189]/
        ├── tvshow.nfo                               # Series-level 1:1 NFO
        └── Season 01/
            ├── S01E01 - Pilot.strm
            └── S01E01 - Pilot.nfo                   # Episode-level 1:1 NFO
```

---

## 📦 Installation & Deployment

### Option A: Via Jellyfin Plugin Repository (Recommended)

1. In the Jellyfin Dashboard, navigate to **Plugins** $\rightarrow$ **Repositories**.
2. Click **+** and add:
   - **Repository Name**: `Emby Federation Plugin`
   - **Repository URL**: `https://raw.githubusercontent.com/FaserF/emby-jellyfin/main/manifest.json`
3. Go to the **Catalog** tab, select **Emby Federation & Bridge**, and click **Install**.
4. Restart your Jellyfin server.

### Option B: Zero-Secret Docker Environment Variables

Configure the plugin completely headless without entering credentials into the Web UI:

```yaml
services:
  jellyfin:
    image: jellyfin/jellyfin:latest
    environment:
      - EMBY_PEER_URL=https://emby.example.com
      - EMBY_PEER_USERNAME=myuser
      - EMBY_PEER_PASSWORD=mypassword
      - JELLYSEERR_API_KEY=your_seerr_api_key
    volumes:
      - /path/to/media/emby:/data/emby
```

### Option C: Manual Compilation (.NET 10 SDK)

```bash
# Build the plugin DLL
dotnet build -c Release Jellyfin.Plugin.Emby/Jellyfin.Plugin.Emby.csproj

# Copy binaries into Jellyfin plugins directory
cp Jellyfin.Plugin.Emby/bin/Release/net10.0/Jellyfin.Plugin.Emby.dll /path/to/jellyfin/plugins/Emby/
cp Jellyfin.Plugin.Emby/bin/Release/net10.0/Jellyfin.Plugin.Emby.pdb /path/to/jellyfin/plugins/Emby/
```

---

## 🔍 Troubleshooting & Diagnostics

- **Items Not Showing in Jellyfin:** Ensure `/data/emby/movies` and `/data/emby/tv` are either mounted into existing libraries or configured as dedicated libraries. Trigger a manual library scan via Jellyfin Dashboard.
- **Remote Emby Rate-Limiting:** If your peer Emby server limits connections, increase `ApiRequestDelayMs` (e.g. `100ms` or `200ms`) and increase `SyncIntervalHours` (e.g. `24` or `48`). Ensure `EnableIncrementalSync = true`.
- **Stream Playback Issues:** If your client cannot reach the peer Emby server directly, set `UseDirectEmbyStreamUrls = false` to route playback through Jellyfin's internal HTTP stream proxy.
- **Unrequested Items:** Add unwanted TMDb IDs to `ExcludedTmdbIds` in settings or append them to `/data/emby/.embyignore`.
<!-- readme:custom-end -->

<!-- readme:install-start -->
## 📦 Installation

1. Open your **Jellyfin Dashboard → Plugins → Repositories**.
2. Add the plugin repository or download the latest release from [GitHub Releases](https://github.com/FaserF/emby-jellyfin/releases).
3. Install the plugin from the catalog and restart Jellyfin.
<!-- readme:install-end -->

<!-- readme:support-start -->
## ❤️ Support This Project

> I maintain this project in my **free time** — bug hunting, new features, and testing on real hardware. Every donation helps keep open-source projects independent and 100% free.

<div align="center">

[![GitHub Sponsors](https://img.shields.io/badge/Sponsor%20on-GitHub-%23EA4AAA?style=for-the-badge&logo=github-sponsors&logoColor=white)](https://github.com/sponsors/FaserF)&nbsp;&nbsp;
[![PayPal](https://img.shields.io/badge/Donate%20via-PayPal-%2300457C?style=for-the-badge&logo=paypal&logoColor=white)](https://paypal.me/FaserF)

</div>

More sponsorship options: [https://fabiseitz.de/sponsor.html](https://fabiseitz.de/sponsor.html)
<!-- readme:support-end -->

<!-- readme:footer-start -->
## 🤖 Autonomous Agent Commands

Interact with `faserf-hermes-agent[bot]` in issues and pull requests:

- `@faserf-hermes-agent review` — Request an on-demand automated code review.
- `@faserf-hermes-agent resolve` — Request autonomous investigation and bugfix PR generation.
- `@faserf-hermes-agent help` — Display supported commands and capabilities.

## 🤝 Contributing

Contributions, issues, and feature requests are welcome via the [issues page](https://github.com/FaserF/emby-jellyfin/issues).

## 📄 License

Distributed under the [MIT License](LICENSE).
<!-- readme:footer-end -->
