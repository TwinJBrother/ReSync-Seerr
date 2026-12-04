# Seerr Sync 2.0 — plugin for Jellyfin 12

When you **remove a TV show or movie from Jellyfin**, the plugin takes care of the rest automatically (about 3 seconds later):

- **Seerr:** clears the media record (equivalent to *Clear Data*). The **Request** button becomes available again.
- **Radarr / Sonarr:** removes the title from **every** configured instance that contains it (movies in Radarr, TV shows in Sonarr). You can have as many instances as you want.

Only entire TV shows and movies are handled. Individual episodes or seasons are ignored.

The plugin **never deletes files**. Jellyfin deletes files when you remove them through its interface; the plugin only updates Seerr, Radarr, and Sonarr afterward.

---

## Table of contents

1. [Before you start](#before-you-start)
2. [Requirements](#requirements)
3. [Installation](#installation)
4. [Configuration](#configuration)
5. [How it works](#how-it-works)
6. [Safety protections](#safety-protections)
7. [Seerr sweep](#seerr-sweep)
8. [Isolation](#isolation)
9. [Cost and performance](#cost-and-performance)
10. [Common scenarios](#common-scenarios)
11. [Known limitations](#known-limitations)
12. [Troubleshooting](#troubleshooting)
13. [Build and publish](#build-and-publish)
14. [Version history](#version-history)
15. [Code structure](#code-structure)

---

## Before you start

- **There is no test mode (dry run).** The plugin performs real actions from the first removal. Removing a title from Radarr/Sonarr loses that title's monitoring and history.
- **Safe first run:** leave Radarr/Sonarr instances **unchecked under "Enabled"** (only Seerr will be affected), or test with a disposable title.
- **Manually reorganizing the library** (moving or renaming folders, changing paths)? Uncheck "Enabled" on the instances first, or disable the plugin in Jellyfin. See [Known limitations](#known-limitations).
- **Verification status:** the plugin has already run on a real server. Removing a movie cleared it from Seerr and Radarr; removing a TV show cleared it from Seerr, and the Sonarr removal was fixed in 2.0.3 (awaiting a new test). The code has been reviewed by inspection and logic simulations. If anything behaves differently from what is described here, the Jellyfin log explains why (see [Troubleshooting](#troubleshooting)).

## Requirements

| Item | Version |
|---|---|
| Jellyfin | 12.x (ABI `12.0.0.0`) |
| .NET (for building) | 10.0 |
| Seerr | optional; administrator API key or one with permission to manage requests |
| Radarr / Sonarr | optional; API v3, one API key per instance |

Seerr is optional. Without it, the plugin only removes titles from Radarr/Sonarr, and **does not** check for pending requests. If you use Seerr, configure it.

## Installation

### Through the Jellyfin repository (recommended)

1. In Jellyfin: **Dashboard > Plugins > Repositories > Add**.
2. Repository URL:
   `https://raw.githubusercontent.com/TwinJBrother/ReSync-Seerr/main/manifest.json`
3. Go to **Catalog**, install (or update) **Seerr Sync**, and **restart Jellyfin**.
4. Configure it under **Dashboard > Plugins > Seerr Sync**.

### Manual

Copy `Jellyfin.Plugin.SeerrSync.dll` into the plugins folder (`plugins/SeerrSync_2.1.0.0/`; in Docker, `/config/plugins/`; on Linux, `/var/lib/jellyfin/plugins/`), **delete folders from previous versions** (same GUID), and restart.

## Configuration

Under **Dashboard > Plugins > Seerr Sync**:

Everything is grouped under **Services**, with three collapsed sections (click to expand): **Seerr**, **Radarr**, and **Sonarr**. Each section title shows a summary (host or number of instances).

- **Seerr:** URL (e.g. `http://localhost:5055`; if using a **Base URL**, include it: `http://host:5055/seerr`) and administrator API key (Seerr > Settings > General).
- **Radarr** (movies) and **Sonarr** (TV shows): click **+ Add instance** as many times as needed. Each instance has **Name** (for identification only), **URL**, **API key**, **Enabled**, and **Remove**. If using a Base URL, include it in the URL (`http://10.0.0.5:8989/sonarr`); without it, the server redirects (307) and each call requires one extra request. Instances with **Enabled** unchecked are ignored.
- **Add to import list exclusion:** prevents import lists from re-adding the removed title.
- **Test connections:** tests Seerr and all enabled instances at once and shows **only failures**, along with the reason (or "All connected").

To disable the plugin, use Jellyfin itself (Dashboard > Plugins). Fixed values, with no UI fields: 3-second wait after removal, maximum of 10 cleanups per sweep, and circuit breaker at 25 removals in 10 minutes.

## How it works

Removal workflow, in order:

1. Jellyfin reports that a TV show/movie was removed. Other item types are ignored immediately.
2. The plugin waits **3 seconds**. Repeated removals of the same title within this period count as one (the latest one wins).
3. **Checks the library again** using TMDB and TVDB. If the title still exists (rename, upgrade, another copy), nothing is done.
4. **Seerr** (if configured): looks up the title.
   - A pending/approved request, an ongoing download, or Seerr not providing request information means **nothing is done in any service**.
   - If the title still exists through another link or ID, **nothing is done in any service**.
   - If its status was already "available" and all links point to missing items, the record is **cleared**, then processing continues to Radarr/Sonarr.
   - If Seerr does not know the title, or there is nothing to clear, processing continues only to Radarr/Sonarr.
5. **Radarr/Sonarr** (if there is an active instance of the appropriate type):
   - **Checks the disk (always):** if the video still exists, Jellyfin merely "lost" the item and the plugin leaves Radarr/Sonarr untouched. For a **movie**, it checks the file and, if the file is gone, its folder (Radarr upgrades replace the file). For a **TV show**, it checks the folder: if the folder is gone, the show is considered deleted. If there is no path, a read error, or the disk is slow (more than 8 seconds), the title is **kept**.
   - Otherwise, it looks up the title in each instance and removes it: Radarr by **TMDB**; Sonarr by **TVDB** (or, if there is no TVDB, it lists the shows and matches by TMDB). Always uses `deleteFiles=false`.
   - An error in one instance does not prevent the others from being processed.

**Retries:** transient errors (network, 408, 429, 5xx) are retried after 10 seconds, 30 seconds, 2 minutes, 5 minutes, 15 minutes, and 30 minutes. Permanent errors (rejected API key, incorrect URL, non-JSON response) are **not** retried. After all attempts are exhausted, the plugin schedules a sweep.

**Without TMDB:** if the removed title has no TMDB ID and Seerr is configured, the plugin cannot look it up (Seerr is queried by TMDB only). In this case, it schedules a sweep instead of acting immediately.

All actions are **idempotent**: repeating a job that failed partway through does not cause damage.

## Safety protections

| Protection | Effect |
|---|---|
| Recheck the library after the wait | Renames and upgrades do not trigger actions. |
| Active request in Seerr | Nothing is touched in any service. |
| Seerr does not provide request information | Keeps everything (when in doubt, takes no action). |
| Title still exists under another link/ID | Keeps everything. |
| Seerr status is in progress/blocked | Does not clear Seerr. |
| Videos still on disk | Does not remove from Radarr/Sonarr (always enabled; cannot be disabled). |
| No path / slow disk / read error | Does not remove from Radarr/Sonarr. |
| Plugin never deletes files | Radarr/Sonarr always receive `deleteFiles=false`. |
| Empty library during a sweep | Sweep is aborted. |
| More than 10 candidates | Sweep is aborted and up to 20 candidates are listed in the log. |
| **Circuit breaker** (fixed: more than 25 removals in 10 minutes) | Cancels pending work, ignores new removals for 1 hour, and postpones sweeps until the pause ends. |
| Redirects | Followed (up to 3) only on the same host. Another host never receives the API key or the `DELETE`; the error shows the destination. |
| HTML 404 | Treated as an incorrect URL, not as "already removed". Only a JSON 404 counts as "already removed". |

## Seerr sweep

Clears Seerr records whose items **no longer exist** in Jellyfin. It acts as a safety net for events that occurred while the server was off or for missed events.

- **When it runs:** when Jellyfin starts and every day at **04:00**. It can also be run manually under **Dashboard > Scheduled Tasks > "Sync Seerr with library" > Execute now**. Failures or the circuit breaker also schedule it.
- **How it decides:** lists Seerr media (250 per page), compares Jellyfin links with existing items, and rechecks **each candidate** using fresh details (which include requests) before clearing it. The same safety rules as regular removals apply.
- **Only affects Seerr.** The sweep never removes anything from Radarr/Sonarr.
- If Seerr is unavailable (for example, it is still starting during boot), the sweep retries with increasing intervals.
- If there are no candidates, nothing is written to the log (except at debug level).

## Isolation

The plugin connects to Jellyfin at **four points**:

1. One event: item **removal** (`ItemRemoved`).
2. One scheduled task: the sweep.
3. One endpoint, `SeerrSync/Test` (administrators only), used by the "Test connections" button.
4. One dedicated service (the engine), registered without replacing any Jellyfin service.

It does **not** listen for added or updated items, playback, sessions, or user data, and it does not add middleware or filters. Therefore:

- new shows, automatic library scans, and metadata refreshes happen without the plugin seeing anything;
- playback on TVs and desktops, and transcoding, do not go through the plugin.

**What it changes:** it only sends `DELETE` requests to Seerr and Radarr/Sonarr, and only for the removed title. In Jellyfin it **only reads** (looks up IDs in the library). It does not write, move, or delete files, and does not trigger scans.

**Secrets:** API keys are stored in the plugin configuration (accessible to administrators) and are **never** written to the log.

## Cost and performance

- **Idle: zero.** No timers, no polling, no handler for added items, no middleware.
- **Per removal:** one short task, one local library lookup, and a few HTTP calls (2 to Seerr + 2 per instance containing the title).
- **One shared `HttpClient`** for all three services, with persistent connections. 5-second connection timeout and 20-second total timeout per call.
- The event handler, which runs on a Jellyfin thread, only checks the type, validates, and schedules work; all heavy work (network and disk) happens outside it. The disk check uses a dedicated thread so a stalled NAS does not consume Jellyfin threads.
- Perceived speed depends on the network and the 3-second delay, which is intentional.

## Common scenarios

| Situation | What happens |
|---|---|
| You delete a movie/show through the Jellyfin interface (files disappear) | In about 3 seconds: Seerr is cleared and the title is removed from Radarr/Sonarr. |
| There is a pending request or a download in progress | Nothing is touched. |
| You rename/move a title and Jellyfin finds it again within 3 seconds | Nothing happens. |
| Radarr replaces a movie file (upgrade) | The movie folder still contains a video: the movie stays in Radarr. |
| The same title exists in two libraries and you remove one copy | Nothing happens (the other copy is found). |
| You remove a Jellyfin library (files remain on disk) | Disk protection keeps Radarr/Sonarr unchanged. If more than 25 removals occur in 10 minutes, the circuit breaker also pauses everything. |
| NAS goes down and Jellyfin "loses" many items | Circuit breaker pauses for 1 hour and cancels pending work. |
| Seerr/Radarr/Sonarr is unavailable | Retries with increasing intervals; then schedules a sweep. |
| Incorrect API key | Clear error in the log; no retry. |
| Show added / automatic scan / playback | No effect. |
| Jellyfin restarts during the 3-second wait | Radarr/Sonarr for that title are not updated; Seerr is handled by the startup sweep. |

## Known limitations

- **Manual reorganization:** moving or renaming folders can be interpreted as a removal if Jellyfin takes longer than the wait period to find the title again and the files are no longer at the old path. The plugin cannot distinguish this from a deletion. Uncheck "Enabled" on the instances (or disable the plugin) before reorganizing.
- **Legitimate bulk removal** (more than 25 in 10 minutes) triggers the circuit breaker; Seerr is updated later by the sweep, but Radarr/Sonarr are **not**.
- **A movie placed directly in the library folder** (without its own folder): the parent folder contains other movies, so it is not automatically removed from Radarr. Radarr creates one folder per movie, so this is rare.
- **A library copy without an identified TMDB/TVDB ID** is not detected by the plugin.
- **Shows with only TMDB (no TVDB)** are found in Sonarr by listing all shows (one larger request).
- **Older Seerr versions:** approved requests that never become "completed" count as active and prevent cleanup. Current Seerr versions mark them as completed.
- **HTTPS with a self-signed certificate** fails to connect; the plugin would retry for about 55 minutes. On a local network, prefer `http`.
- **Clear Data** also deletes the completed request history for that media.

## Troubleshooting

Plugin logs are in the Jellyfin log (Dashboard > Logs), with the prefix `Jellyfin.Plugin.SeerrSync.SyncEngine`. Useful messages:

| Message | Meaning |
|---|---|
| `Seerr cleared: ...` | Record cleared in Seerr. |
| `Removed from Radarr (name): ...` | Title removed from that instance. |
| `... kept in all services` | A safety check prevented any action (the reason is on the same line). |
| `files still exist on disk (or could not be checked)` | Disk protection kept Radarr/Sonarr unchanged. |
| `CIRCUIT BREAKER: more than N removals...` | Bulk removals; plugin paused for 1 hour. |
| `Sweep aborted: ...` | Library is empty or candidate count exceeds the maximum. |
| `... returned 401/403` | API key rejected or insufficient permissions. |
| `... redirected to <URL>; use that URL` | Redirect was to another host (or exceeded 3 hops); enter the indicated URL, including the base path if applicable. |
| `response is not JSON` | Incorrect URL or an intermediate proxy. |
| `... (will retry)` | Transient error; another attempt will be made. |

**Nothing happens when removing a title:**
1. Is the plugin enabled in Jellyfin, and is Seerr or at least one instance configured and valid? (The startup log reports if it is inactive.)
2. Use **Test connections**.
3. Look for the title's line in the log: a safety check probably kept it.
4. Did the title have a TMDB ID? Without TMDB, when Seerr is configured, the sweep handles it.

**Seerr was cleared but Radarr/Sonarr was not:** check for the `files still exist on disk` line. If the title's folder really no longer exists, update the plugin (versions before 2.0.3 handled this incorrectly for TV shows).

**The test button reports an error after installation:** restart Jellyfin.

## Build and publish

### Through GitHub (no installation required)

The repository has two workflows in `.github/workflows/`:

- **Build:** runs on every push and builds the plugin. Green check = build succeeded; if a red X appears, open the run and read the `error CS...` lines. It locates the `.csproj` anywhere in the repository.
- **Release:** under **Actions > Release > Run workflow**, enter the version (e.g. `2.1.0.0`). It builds, creates the release with `SeerrSync_<version>.zip`, and updates `manifest.json` (the new version is placed first; previous versions remain).

If Release fails to update the manifest due to permissions: go to **Settings > Actions > General > Workflow permissions > Read and write permissions** and run it again.

### Locally

From inside the `Jellyfin.Plugin.SeerrSync` folder:

```
./build.sh        # Docker only; generates dist/SeerrSync_<version>/Jellyfin.Plugin.SeerrSync.dll
```

Or, with the .NET 10 SDK: `dotnet publish -c Release`.

## Version history

- **2.1.0** — unified page under **Services** (Seerr, Radarr, and Sonarr collapsed) with one **Test connections** button that identifies failures. Removed from the UI: "Enabled" (use Jellyfin), wait time, maximum cleanups, and circuit breaker; these are now fixed values (3 seconds, 10, and 25). Existing settings remain valid; removed fields are ignored.
- **2.0.4** — disk protection became fixed (always enabled); the option was removed from the UI and configuration.
- **2.0.3** — fixed: removal of **TV shows** from Sonarr was skipped when the show's folder had already been deleted. Duplicate quotation marks were removed from logs.
- **2.0.2** — removed the "Also delete files" option: the plugin never deletes files.
- **2.0.1** — redirects are now followed within the same host (Base URL, http→https); redirect errors show the destination.
- **2.0.0** — lean rewrite, with breaking changes compared with 1.x:
  - **removed:** dry run, 404 sensor and index, status dashboard and endpoint, configuration migration, HTTP client cache, and per-instance lock (old configuration fields are ignored);
  - **new:** code ~3x smaller (about 720 lines of C#, compared with ~2,100), collapsible instances, one HTTP client, one retry routine, one safety decision for removal and sweep, and a circuit breaker that cancels pending work.

## Code structure

```
.github/workflows/
  build.yml                  builds on every push
  release.yml                publishes the release and updates manifest.json
Jellyfin.Plugin.SeerrSync/
  Plugin.cs                  plugin, configuration, service registration, test endpoint
  Clients.cs                 shared HTTP layer + Seerr, Radarr, and Sonarr clients
  SyncEngine.cs              engine: event, retry queue, decision rules, sweep, scheduled task
  Configuration/configPage.html   configuration page
  Jellyfin.Plugin.SeerrSync.csproj, build.yaml, build.sh
```

Project decisions, one line each:

- **`Enqueue`:** the only "run after a delay, with retries" routine. Same key = latest call wins (debouncing and sweep coalescing).
- **`Judge`:** the single decision (keep everything / Radarr-Sonarr only / clear Seerr), used by both removal and sweep.
- **`Review`:** queries Seerr, decides, and clears; shared by both flows.
- **`Fail`:** the single error handler (retry or abort).
- **`Endpoint`:** the target service (name, URL, key) travels as one object through every HTTP call.
