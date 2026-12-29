# AIO Stream (Jellyfin plugin) — ALPHA

Adds a **Stream (ALPHA)** button to the Jellyfin home page. It opens a page styled like
Jellyfin where users can browse, search and stream content from your
[AIOStreams](https://github.com/Viren070/AIOStreams) installation (and the debrid service
configured in it). Nothing is added to your libraries, so Sonarr, Radarr and Seerr are unaffected.

What the page has:
- A sidebar (a bottom bar on phones) with Home, Search, Random pick, Continue Watching, Notifications
  and, when the Anime Calendar plugin is installed, its calendar
- Home: a spotlight of trending titles, Continue Watching, the anime episodes that aired this week, a
  paged poster grid with a tab per catalog, and two side lists (e.g. Top Airing and Upcoming) that each
  user can switch to any catalog. With the Anime Calendar plugin, also the week's airing schedule
- A tab per type (Movies, Series…) with catalog/genre filters and infinite scroll
- Search with live results, from the box in the header or a slide-out panel with recent searches
  (press `/` anywhere), plus a full results page
- Detail pages with seasons/episodes, a source picker (with a preference for low or high bitrate sources),
  trailer, watched marks and resume
- A Subscribe button on shows that are airing or coming soon, with a notification on the page when they
  premiere and when new episodes are out
- A watch page: the player sits in a 16:9 box (full screen on demand) with the season's episodes
  (or the sources, for a movie) in a side panel, plus Auto next, previous/next episode and a source switch.
  Anime also get a details card and the episode's comments from AniList's forum
- A player with an audio and subtitle panel (file and addon subtitles, language search, subtitle size
  and style), a quality menu (360p up to the video's own size), speed, picture-in-picture, keyboard shortcuts, Skip intro / Skip ending, Up Next, playback
  info and an "open in external player" option
- ASS/SSA subtitles drawn as the release made them (fonts, colours, positions, signs) by libass in the
  browser, with the fonts attached to the file; a **Look: Original / Plain** switch in the subtitle panel
- PGS picture subtitles (as on Blu-ray), drawn over the video
- Watch progress, track choices, subscriptions and preferences saved per Jellyfin user on the server, so
  they follow the user to every device
- Optional AniList linking: anime episodes a user finishes update their AniList list

Playback picks the lightest method that works in the browser:
1. **Direct**: the file is relayed as is.
2. **Remux**: video copied, audio converted to AAC stereo, repackaged as MP4 (e.g. MKV with AC3/DTS).
3. **Transcode**: video re-encoded to H.264 (e.g. HEVC 10-bit in browsers that can't play it, or a
   file above the bitrate limit).

The browser and the player fall back to the next method if one fails. A slow connection isn't a failure:
see [Quality and slow connections](#quality-and-slow-connections). When a device can't decode a release's video
(iPhones, with some Blu-ray copies), it remembers that for a month and transcodes the release's other episodes at once. Remux and transcode use Jellyfin's
own ffmpeg. Safari, browsers on iOS and the Jellyfin iOS app get remuxed and transcoded video as HLS,
because they can't play an MP4 that is still being written. Audio and subtitle choices follow each user's
Jellyfin playback preferences (preferred languages, subtitle mode), and the last choice per show is
remembered.

The player checks the video profile, bit depth, level, container and audio format before choosing a
play method. For 10-bit, HDR and high-resolution sources it also asks the browser about decoding at
the file's dimensions, frame rate and bitrate when that information is available. The extra check
waits up to 250 ms, then uses the browser's format support and normal playback fallback.
Playback Info identifies PQ and HLG sources. An SDR display alone does not trigger transcoding
because the browser may handle the conversion. When HDR is transcoded, for a lower quality or a browser that can't
play it, its colours are converted to SDR.

Skip intro / Skip ending uses the file's own chapters when they are named (OP, Opening, ED, Ending,
Credits…), otherwise [AniSkip](https://api.aniskip.com)'s times for anime.

What plays is reported to Jellyfin, so the dashboard shows it with the title's poster. If a compatible
build of the Achievement Badges plugin is installed, playback counts there too; see
[docs/achievement-badges.md](docs/achievement-badges.md).

## Quality and slow connections
**Quality**, in the player's settings, offers Auto, Original and every smaller size the server allows:

| Quality | About |
|---|---|
| 1440p | 10 Mbps |
| 1080p | 6 Mbps |
| 720p | 3 Mbps |
| 480p | 1.5 Mbps |
| 360p | 0.8 Mbps |

- **Auto** checks how fast the connection is as a video starts, while the file's details are read, and converts only
  files that need more than 80% of it: to the largest size that takes up to 70%, the file's own included (a 34 Mbps 1080p
  file becomes 1080p at 6 Mbps on a 9 Mbps connection). It doesn't change while a video plays. The check downloads random
  data from the server for up to two seconds (12 MB at most) and counts for ten minutes on that network. It's done again
  as an episode ends, so the next one needn't wait. Files the browser loads straight from the debrid service (**Play
  through the server** off) don't use that connection, so Auto leaves them alone.
- Away from home Auto is the default; at home, and when the server can't tell where a viewer is, Original is.
- None takes more than the original does, or than a bitrate limit allows.
- The choice is kept on the device, as a maximum: with 480p picked, a 1080p episode is converted to 480p and a
  480p one plays as is.
- Home and away each keep their own, so a phone can use 480p on mobile data and the original on Wi-Fi. Until something
  is picked away, it's the smaller size picked at home, if any, or Auto. A home reached through a tunnel or a public address looks like any other network:
  **This is my home network**, at the bottom of the menu, tells the device it's home. Behind a reverse proxy this needs the
  viewer's address in `X-Forwarded-For`, `X-Real-IP` or `CF-Connecting-IP`, which most send; without it there's one
  quality for both.
- Each viewer on a smaller size is a video conversion on the server, for as long as they watch. 4K sources are the
  heaviest.
- If a video can't be converted, the original plays instead. So it does while the server is converting for as many others
  as **Viewers to convert for at once** allows; a video the browser can't play without converting then asks to try later.

**When a connection is too slow**, the player keeps loading what it's playing and doesn't convert by itself. After 10
seconds of loading, or three pauses to load within a minute, it offers a quality that fits the speed the video arrives
at. With Auto that counts for this video, and Auto stays on for the next. Otherwise it only converts by itself when the
browser can't play a video or a bitrate limit is set.
If the connection drops, it tries to pick up from the same spot for about 40 seconds before showing an error.

**Prefer**, on the source list, puts low or high bitrate sources first, and plays the first one:
- *Recommended* is AIOStreams' own order. The choice is kept on the device.
- Sources that would be a bad pick come last: not cached at the debrid service, filmed in a cinema, of unknown size, or
  not in a language of AIOStreams' first choice. So do sources under 480p for *Low bitrate*, and those over the
  viewer's bitrate limit for *High bitrate*.
- A video that was left part way goes on with the file it was started with.
- Openings and endings without credits (NCOP, NCED), which some addons list for an episode, always come last. They're
  labelled *Not the episode* and never start by themselves.

For a slow connection, *Low bitrate* is worth trying first: a small file often needs no conversion.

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

Where the button goes: into a row of home-screen pill buttons with the id `customHomeActionButtons`
if one exists (it takes their look and slide-in), otherwise into the header next to search, otherwise
into its own pill row above the first home section, otherwise as a floating button in the corner.

The page itself is at `https://<your-jellyfin>/AioStream/Watch` if you'd rather link it elsewhere.

### AniList (optional)
Lets users connect their AniList account so the anime they finish on the Stream page updates their list.
1. Create an API client at [anilist.co/settings/developer](https://anilist.co/settings/developer). Its
   redirect URL is shown on the plugin's settings page: `https://<your-jellyfin>/AioStream/AniList/Callback`,
   with the address people open Jellyfin with.
2. Put the client ID and secret in Dashboard → Plugins → AIO Stream → AniList, and save.
3. Each user connects their own account from their picture at the top right of the Stream page.

An episode counts as finished once playback passes 80% of it, or when it's marked as watched. Progress on
AniList never goes down, and entries already marked Completed are left alone. AniList sign-ins last a
year, after which the page asks the user to reconnect.

## Settings
| Setting | Default | What it does |
|---|---|---|
| Manifest URL | — | Your AIOStreams manifest. Kept on the server; users never see it. |
| Add the button | on | Inject the button through File Transformation. |
| Show on every page | off | Show the button in the header everywhere, not only on Home. |
| Admins only | off | Hide the button and refuse the page's API for non-admins. |
| Play through the server | on | Files browsers can play pass through Jellyfin (hides debrid links; the debrid service sees one IP; uses your upload). Off: browsers load them straight from the debrid service, which starts much faster when the server's own connection to it is slow; viewers see the links and the debrid service sees their IPs. Either way the server reads files for subtitles and audio tracks, and repackages/converts what browsers can't play (that part always goes through the server). |
| Allow remux | on | Allow the audio-convert/repackage step. |
| Allow video transcoding | on | Allow re-encoding video. Off also removes the Quality menu. |
| Use hardware encoding | on | Encode on the GPU with the type set in Dashboard → Playback → Transcoding (NVENC, QSV, VAAPI, AMF or VideoToolbox, including its VA-API/QSV device). If Jellyfin's hardware acceleration is off, or the encoder fails, the CPU (libx264) is used; after a failure the GPU isn't tried again for 30 minutes. |
| Viewers to convert for at once | 3 | Limits how many viewers video is re-encoded for at the same time (0 = no limit). Past it, viewers who picked a lower quality get the original, and those whose browser can't play a video without re-encoding have to wait. Repackaging doesn't count, nor do videos paused for over a minute. |
| Max transcode height | 1080 | Cap for transcoded output, and the largest size the Quality menu offers besides Original. |
| Local bitrate limit | 0 (none) | Mbps cap for viewers on your local network (as Jellyfin's network settings define it). Files above it are transcoded down. |
| Internet bitrate limit | 0 (follow Jellyfin) | Mbps cap for viewers outside your network. 0 uses Dashboard → Playback → Streaming → Internet streaming bitrate limit. A user's own Remote client bitrate limit (Dashboard → Users → user) lowers it further for that user. |
| Home rows | 12 | Number of catalog rows on the page's Home. |
| Cache minutes | 30 | How long catalog and meta answers are cached. |
| Addon timeout | 30 s | How long to wait for AIOStreams. |
| AniList client ID and secret | — | Your AniList API client (see [AniList](#anilist-optional)). Without both, there's no AniList option on the page. |

## Data and outside services
Per-user data is kept in Jellyfin's data folder, under `aiostream/`: one file per user in `users/`, and the
connected AniList accounts, sign-in tokens included, in `anilist.json`. Treat that file like a password.
Each browser also keeps a copy of its user's data, so the page still has it when the server can't be reached.
Text subtitles read from MKV files are kept in Jellyfin's cache folder, under `aiostream/subtitles`: at most 100 MB,
and Jellyfin's own cache clean-up removes what hasn't been used for 30 days. It's safe to delete.

Besides AIOStreams and the debrid service, the server contacts these for anime and episode information:
AniList (airing times, details, comments, list updates), arm.haglund.dev (matching IDs between sites),
AniSkip (intro and ending times) and TVmaze (missing episode details). Trailers play from YouTube in the
viewer's browser.

## Limitations (alpha)
- Decoding and converting HDR colours are always on the CPU; only encoding uses the GPU.
- Dolby Vision files without an HDR10 layer (profile 5) aren't recognised as HDR, so their colours are wrong once
  transcoded.
- The bitrate limit is checked against the file's average bitrate. Below 2.5 Mbps the output is
  scaled to 720p, below 1.2 Mbps to 480p (unless the viewer picked a quality).
- A lower quality saves data between Jellyfin and the viewer only: the server still downloads the whole file. It
  doesn't help when the debrid service is what's slow, and the player can't always tell the two apart.
- With **Play through the server** off, lower qualities still go through the server and use its upload.
- *High bitrate* often picks 4K HDR files, which many browsers can't play as they are. Those get converted.
- VobSub (DVD) and DVB picture subtitles can't be shown. PGS subtitles can, but their size and style can't
  be changed. ASS/SSA subtitles are styled only in MKV files whose
  index lists their lines (see below); otherwise they show as plain text.
- Watch progress and watched marks are the Stream page's own: they don't appear in Jellyfin's Continue
  Watching.
- New episodes of subscribed shows are only looked for while the Stream page is open (about every 15
  minutes), and notifications appear on that page only.
- Only the web client (and apps that wrap it) shows the button. Native TV and mobile apps don't.
- Torrent-only results (no debrid link) can't be played. Configure a debrid service in AIOStreams.
- With proxying on, every stream uses your server's upload bandwidth. Behind Cloudflare's proxy, video
  traffic also passes through Cloudflare, whose plan terms limit serving large amounts of video.
- Anyone signed in to Jellyfin can use it unless **Admins only** is on. Playback links are
  random, unguessable and expire after 12 hours idle.

## Third-party code
The ASS renderer is [JASSUB](https://github.com/ThaUnknown/jassub) 2.5.38 (MIT), bundled in
`Jellyfin.Plugin.AioStream/Web/jassub` by `tools/build-jassub.sh` with one change: low-latency
("desynchronized") canvases are turned off, because Chrome on Windows can show them as a black box over
the video. Its WebAssembly build contains libass, FreeType, HarfBuzz, FriBidi and others under their own
licences; see `Web/jassub/NOTICE.txt`.

## Troubleshooting playback
Open the browser console on the Stream page and filter for `[AIO Stream]`. Each step is logged: number of
sources, the file probe (codecs, how long it took), the play method and its URL (ticket shortened), when
the file's info reached the browser, when playback starts, stalls, and errors. On phones and TVs, which have
no console, **Playback details** in the player's settings shows the same log with a Copy button, along with the plugin's
version, the network, the play method and how far the server has got. So does **Details** on a playback error. It
names the file but holds no links or sign-ins, so it can be shared.

Each request to a debrid server waits a second or more before data arrives, and opening a file takes
several: its start, the seek index at its end, then the position wanted. The server keeps the start of
the file, the seek index and the first seconds of video of the last few files played in memory, so after
the probe, starting, seeking and switching tracks fetch only the position wanted. MKV releases with many
subtitle tracks carry tens of MB of fonts at the start; Jellyfin's ffmpeg never needs them (subtitles are
sent as text), so it skips them instead of downloading them.

What will probably be played next is opened before Play is pressed: a movie, or a show's next episodes, once its page
has been open for a moment (not a source the debrid service would have to download first); and the next episode in the
last three minutes of this one. For iPhones, iPads and Safari the server then also makes the next episode's first half
minute, so that it starts sooner. If it isn't played after all, that's thrown away; if it has to be converted, it's only
made while a place is left for another viewer.

The server log has a line for each download from the debrid server: `AIO Stream: source of <file>
answered in <n> s, then sent <n> MB in <n> s (<n> Mbps)`. Subtitles from the file and audio tracks the
browser can't play are read by the server even when "Play through the server" is off, so the server needs
to download faster than the file's bitrate. When it can't, the page says so: subtitles restart a little
ahead of the picture (some lines are missed), and another audio track falls back to the original one
instead of pausing again and again.

**Subtitles from MKV files** are read from the file's index when it lists each subtitle line (mkvmerge,
which muxes nearly every release, does by default, and so does ffmpeg): the server reads just those few
bytes from the debrid server, nearest the playhead first and then up to five minutes ahead, with nearby windows prioritised on slow sources.
It keeps text lines on disk, so watching the same file again, by anyone and after a restart too, doesn't ask the debrid server for them again.
The player waits up to two seconds for subtitles before playback. Late cues may miss opening dialogue.
Indexed text can appear in plain form while JASSUB loads ASS styles. The current text window is split
so the first few seconds can arrive independently. The server also keeps a bounded in-memory cache of
indexed text for the same stream ticket for up to 12 hours or until restart. Fonts are sent compressed, and
the browser keeps them: other episodes with the same fonts don't load them again. The server still reads each file's
attachments to identify them. The console says `subtitles: reading track
<n> … from the file's index` and `libass drawing`; the server log has `read the subtitle index of <file>`.
Files without such an index (and MP4) fall back to ffmpeg, described next.

Subtitles from the file are otherwise streamed to the page line by line by ffmpeg. Some reverse proxies hold a streamed
response back until a buffer fills, which for subtitles can take many minutes (nginx's default
buffering, Cloudflare). The plugin asks proxies not to (`X-Accel-Buffering: no`,
`Cache-Control: no-transform`). If no bytes arrive for eight seconds, even while paused, the page loads subtitles in short pieces
instead and remembers that for a day; the browser console then says "no subtitle data arrived".

The Jellyfin server log has a line for each ffmpeg run: `AIO Stream: remux started for <file> at <n> s`,
`… sent its first data after <n> s`, `… sent <n> MB in its first 10 s`, and `… finished / stopped by the
page after <n> s, <n> MB sent`, with ffmpeg's error if it failed. If the browser starts playing long after
"sent its first data", or the first 10 s carry much less than the file's bitrate × 10, the connection
between Jellyfin and the browser is the bottleneck (home upload speed, a reverse proxy or Cloudflare). Each player page runs one remux at a time; it also writes the file's text
subtitles, so a file is downloaded once, at the pace it's watched.

The page lives at `/AioStream/Watch` (the old `/AioStream/Web` redirects there): several plugins treat any
path ending in `/web` as Jellyfin's own page and inject into it. It also deliberately has no closing `</head>`/`</body>` tags. Other plugins (Media Bar, Jellyfin Enhanced,
Custom Tabs, Home Screen Sections…) insert their scripts before those tags in any HTML page Jellyfin
serves, and those scripts interfere with this page.

## Releasing a new version
GitHub → Actions → Release → Run workflow, enter a version like `1.0.0.0`.
The workflow runs the tests, and only if they pass builds the DLL, publishes a GitHub release with the zip, and adds the
version (with its MD5 checksum) to `manifest.json`. The tests also run on every push to `main`.

## Tests
    for t in tools/test-*.mjs; do node $t || break; done
    dotnet run --project tools/ServerTests
The first need Node.js 22 and check the page's own code; the second need the .NET 10 SDK and check the server's.

## Build manually
Needs the .NET 10 SDK.

    dotnet publish Jellyfin.Plugin.AioStream -c Release -o out
Copy `out/Jellyfin.Plugin.AioStream.dll` into a new folder under your Jellyfin
`plugins/` directory (e.g. `plugins/AioStream_1.0.0.0/`), make sure the jellyfin user owns that
folder, then restart Jellyfin.
