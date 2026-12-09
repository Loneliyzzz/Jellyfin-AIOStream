# AIO Stream (Jellyfin plugin) — ALPHA

Adds a **Stream (ALPHA)** button to the Jellyfin home page. It opens a page styled like
Jellyfin where users can browse, search and stream content from your
[AIOStreams](https://github.com/Viren070/AIOStreams) installation (and the debrid service
configured in it). Nothing is added to your libraries, so Sonarr, Radarr and Seerr are unaffected.

What the page has:
- Home rows from the addon's catalogs, plus Continue Watching
- A tab per type (Movies, Series…) with catalog/genre filters and infinite scroll
- Search grouped by type
- Detail pages with seasons/episodes, a source picker, trailer, watched marks and resume
- A player with audio/subtitle selection, addon subtitles, speed, picture-in-picture,
  keyboard shortcuts, Up Next, playback info and an "open in external player" option

Playback picks the lightest method that works in the browser:
1. **Direct**: the file is relayed as is.
2. **Remux**: video copied, audio converted to AAC stereo, repackaged as MP4 (e.g. MKV with AC3/DTS).
3. **Transcode**: video re-encoded to H.264 (e.g. HEVC 10-bit in browsers that can't play it).

The browser and the player fall back to the next method if one fails. Remux and transcode use
Jellyfin's own ffmpeg. Audio and subtitle choices follow each user's Jellyfin playback
preferences (preferred languages, subtitle mode), and the last choice per show is remembered.

## Install from repository
1. Dashboard → Plugins → Repositories (Catalog → gear icon) → add:
   - Name: `AIO Stream`
   - URL: `https://raw.githubusercontent.com/Loneliyzzz/Jellyfin-AIOStream/main/manifest.json`
2. Catalog → AIO Stream → Install, then restart Jellyfin.

Requires Jellyfin 12.x.

## Setup
1. Dashboard → Plugins → AIO Stream.
2. Paste your AIOStreams **manifest URL** (AIOStreams → Configure → Save → copy the manifest link;
   it ends in `/manifest.json`; a `stremio://` link works too). Press **Test** to check that the addon
   answers, and which catalogs, search and stream support it offers.
3. Save.
4. The button. Either:
   - Install the **File Transformation** plugin. AIO Stream then adds the button by itself (restart
     Jellyfin after installing either plugin), or
   - with the **JavaScript Injector** plugin, add this script (enabled, for all users):

         (function(){var b=location.pathname.split('/web/')[0];var s=document.createElement('script');s.src=b+'/AioStream/Button.js';document.head.appendChild(s);})();

The page itself is at `https://<your-jellyfin>/AioStream/Web` if you'd rather link it elsewhere.

## Settings
| Setting | Default | What it does |
|---|---|---|
| Manifest URL | — | Your AIOStreams manifest. Kept on the server; users never see it. |
| Add the button | on | Inject the button through File Transformation. |
| Show on every page | off | Show the button in the header everywhere, not only on Home. |
| Admins only | off | Hide the button and refuse the page's API for non-admins. |
| Proxy streams through Jellyfin | on | Play through the server (hides debrid links, needed for remux/transcode, subtitles and headers). Off = browsers fetch the debrid link directly; less server bandwidth, but remux/transcode and embedded subtitles are unavailable. |
| Allow remux | on | Allow the audio-convert/repackage step. |
| Allow video transcoding | on | Allow re-encoding video (CPU heavy). |
| Max transcode height | 1080 | Cap for transcoded output. |
| Home rows | 12 | Number of catalog rows on the page's Home. |
| Cache minutes | 30 | How long catalog and meta answers are cached. |
| Addon timeout | 30 s | How long to wait for AIOStreams. |

## Limitations (alpha)
- Transcoding is CPU only (libx264); hardware acceleration settings aren't used yet.
- Picture subtitles (PGS/VobSub) can't be shown. ASS/SSA subtitles show as plain text, without styling.
- Watch progress and watched marks are stored in each browser, not on the server, and don't
  appear in Jellyfin's own Continue Watching.
- Only the web client (and apps that wrap it) shows the button. Native TV and mobile apps don't.
- Torrent-only results (no debrid link) can't be played. Configure a debrid service in AIOStreams.
- With proxying on, every stream uses your server's upload bandwidth.
- Anyone signed in to Jellyfin can use it unless **Admins only** is on. Playback links are
  random, unguessable and expire after 12 hours idle.

## Releasing a new version
GitHub → Actions → Release → Run workflow, enter a version like `1.0.0.0`.
The workflow builds the DLL, publishes a GitHub release with the zip, and adds the
version (with its MD5 checksum) to `manifest.json`.

## Build manually
    dotnet publish Jellyfin.Plugin.AioStream -c Release -o out
Copy `out/Jellyfin.Plugin.AioStream.dll` into a new folder under your Jellyfin
`plugins/` directory (e.g. `plugins/AioStream_1.0.0.0/`), make sure the jellyfin user owns that
folder, then restart Jellyfin.
