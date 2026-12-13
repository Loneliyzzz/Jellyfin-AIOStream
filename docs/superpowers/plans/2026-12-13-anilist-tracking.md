# AniList Tracking Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Anime watched through AioStream updates the user's AniList list, with a connect button at the top right.

**Architecture:** A new singleton `AniListAccounts` keeps each Jellyfin user's AniList token on the server, runs the
OAuth code flow and saves list entries; `StreamController` exposes it; the Stream page shows the account button and
asks the server to track an episode when it counts as watched. The update rule is a dependency-free record.

**Tech Stack:** .NET 10 / ASP.NET Core (Jellyfin 10.11 plugin), System.Text.Json, AniList GraphQL + OAuth; vanilla JS page.

**Spec:** `docs/superpowers/specs/2026-12-13-anilist-tracking-design.md`

## Global Constraints
- AniList only. Endpoints: authorize `https://anilist.co/api/v2/oauth/authorize`, token `https://anilist.co/api/v2/oauth/token`, API `https://graphql.anilist.co`.
- Callback path `/AioStream/AniList/Callback`; tokens never reach the browser.
- Watched = the page's existing FINISHED_AT (80%).
- No new NuGet or npm dependencies.

## Review Focus
- A redirect address that isn't `…/AioStream/AniList/Callback` (or has a query) is refused: `StartUrl` returns null.
- A callback with an unknown, reused or 10-minute-old state, or no code (user pressed Deny), stores nothing and lands on `Watch?anilist=failed`.
- An expired or revoked token (HTTP 401 or "Invalid token") marks the account expired; the page shows Reconnect.
- Completed entries and progress already at/past the episode are left alone; progress never goes down.
- Episode numbers past the entry's count are clamped to it (completes the entry).

---

### Task 1: Update rule (`AniListSave`)

**Files:**
- Create: `Jellyfin.Plugin.AioStream/AniListSave.cs`
- Test: scratchpad console `anilist-rule-test` (compiles `AniListSave.cs` only; the repo has no test project)

**Interfaces:**
- Produces: `public sealed record AniListSave(int Progress, string Status, bool Started, bool Finished)` with
  `public static AniListSave? For(string? status, int progress, int? episodes, int episode)`; status null = not on the list.

- [ ] Step 1: test asserts: `For(null,0,12,1)` = (1, CURRENT, Started, !Finished); `For("PLANNING",0,12,3)` Started;
  `For("CURRENT",4,12,5)` = (5, CURRENT, !Started); `For("CURRENT",5,12,5)` null; `For("CURRENT",7,12,5)` null;
  `For("COMPLETED",12,12,1)` null; `For("CURRENT",11,12,12)` = (12, COMPLETED, Finished); `For("CURRENT",0,12,15)` = (12, COMPLETED);
  `For("REPEATING",2,12,3)` = (3, REPEATING); `For("PAUSED",2,null,3)` = (3, CURRENT); `For(null,0,1,1)` = (1, COMPLETED, Started, Finished).
- [ ] Step 2: run it, expect a compile failure (no `AniListSave`).
- [ ] Step 3: implement `For`.
- [ ] Step 4: run, expect "all checks passed".

### Task 2: Accounts, OAuth and tracking (server)

**Files:**
- Create: `Jellyfin.Plugin.AioStream/AniListAccounts.cs`
- Modify: `PluginConfiguration.cs` (`AniListClientId`, `AniListClientSecret`), `PluginServiceRegistrator.cs` (singleton),
  `AnimeSchedule.cs` (`EpisodeEntryAsync` private → public), `StreamController.cs` (endpoints), `Configuration/configPage.html` (AniList section)

**Interfaces:**
- `AniListAccounts.Available` (client ID and secret set); `string? StartUrl(Guid user, string? redirect)`;
  `Task<bool> FinishAsync(string? state, string? code, CancellationToken ct)`;
  `Task<JsonObject> StatusAsync(Guid user, CancellationToken ct)` → `{available, connected, name, avatar, expired}`;
  `Task RemoveAsync(Guid user, CancellationToken ct)`;
  `Task<JsonObject> TrackAsync(Guid user, int mediaId, int episode, CancellationToken ct)` → `{result: updated|unchanged|reconnect|disconnected|error, title, progress, status, message}`.
- Endpoints: `GET AioStream/AniList`, `POST AioStream/AniList/Connect?redirect=`, `GET AioStream/AniList/Callback` (anonymous, redirects to `../Watch?anilist=connected|failed`),
  `POST AioStream/AniList/Disconnect`, `POST AioStream/AniList/Track?id=` (`skipped` when the ID has no AniList entry).
- Storage: `<DataPath>/aiostream/anilist.json`, `{ "<user N guid>": {token, expires (unix s), id, name, avatar, expired} }`, temp file + move.
- Mutation omits `started`/`finished` variables unless set (an explicit null would clear AniList's dates).

- [ ] Step 1: implement; `dotnet build -c Release` → 0 warnings, 0 errors.

### Task 3: Stream page

**Files:** Modify `Jellyfin.Plugin.AioStream/Configuration/streamPage.html`

- `api(path, opts)` gains `opts.method` / `opts.body` (JSON).
- Header button `#hdrAniList` before `#btnUser`: hidden unless `available`; avatar when connected, `listCheck` icon otherwise; amber dot when expired; opens `listSheet('AniList', …)` with Connect / Connected as NAME (opens profile) / Reconnect / Disconnect.
- Connect posts the absolute callback address (`new URL(BASE + '/AioStream/AniList/Callback', location.href)`) and navigates the top window to the returned URL; on return, `?anilist=` shows a toast and is removed from the address.
- `aniTrack(id)` (only when connected and not expired): toasts "AniList: TITLE · Episode N" / "· Completed", a reconnect note, or the error.
- Calls: `updateWatch` when `played` turns true (`videoId || metaId`); `setPlayed(..., true)`; `setAllPlayed(meta, true)` for the last aired episode of each season (season 0 skipped).

- [ ] Step 1: implement; inline script parses (`node` check); preview of the header button and sheet in a browser.
