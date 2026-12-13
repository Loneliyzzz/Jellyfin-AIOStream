# AniList tracking for AioStream: design

## Intent
What people watch through AioStream updates their AniList list, the way Ani-Sync does for the Jellyfin library
(Ani-Sync can't see AioStream streams: they aren't library items). AniList only for now; MyAnimeList later.

## Goals
- A button at the top right of the Stream page to connect, show and disconnect the user's AniList account.
- An anime episode that passes 80% (the point AioStream already marks it watched) updates the list, and so does
  marking an episode, a movie or a whole show watched by hand.
- A short message confirms each update ("AniList: Black Clover · Episode 11") or says it failed.

## Non-goals
- MyAnimeList (later). Retrying failed updates later. Counting rewatches. Lowering progress when unmarking.
- Tracking non-anime: titles with no AniList entry are skipped silently.

## Constraints
- The admin registers one AniList API client (client ID, secret, redirect URL) in AioStream's settings; without
  it the button isn't shown.
- Sign-ins stay on the server, per Jellyfin user, never sent to the browser. AniList tokens last a year and can't
  be refreshed: an expired one shows "Reconnect".

## Approaches
1. Reuse Ani-Sync's stored AniList sign-in: no setup, but needs Ani-Sync and its private settings format.
2. AioStream's own connect (picked): works without Ani-Sync; costs one AniList app registration.

## Design
- Settings page: AniList client ID and secret; shows the redirect URL to register
  (`<server>/AioStream/AniList/Callback`).
- Connect: the page asks the server for a sign-in link (the server remembers the user and the redirect URL for
  10 minutes under a random state), opens AniList; AniList returns to the callback, which exchanges the code,
  stores the token with the AniList name and avatar, and sends the browser back to the Stream page.
- Update rules (server): find the AniList entry and its episode number with the existing episode mapping
  (Kitsu, MAL, AniList and IMDb IDs). Read the user's entry. Completed: leave alone. Progress already at or past
  the episode: leave alone. Else set progress to the episode, status Watching (Repeating stays Repeating), or
  Completed at the entry's last episode (movies too), with a start date when the entry is new or Planning and
  a finish date when completed.
- Whole show marked watched: the last aired episode of each season is sent.

## Left to the builder
Storage format, endpoint names, the menu's look (reuses the page's action sheet).
