# AIOStream and Achievement Badges on Jellyfin 12

1. Stop Jellyfin and back up the existing plugin DLLs.
2. Replace each DLL in its existing plugin folder with the matching file from this build. Keep the existing configuration, metadata and data files. Avoid installing a second copy of either plugin.
3. Restart Jellyfin and reload the Stream page so it uses the new player code.

When both builds are loaded, the Stream page reports positions to Achievement Badges automatically. No API key or additional configuration is needed. Each plugin can still run independently.

To verify, play a movie or episode at least one minute long that this account hasn't completed in the last six hours. Watch at least 80% and close the player or let playback finish. Check the user's achievement counters and look for `AIOStream credited` in the server log. The normal duplicate, rate and points rules still apply. A jump to the credits does not count as watching the skipped portion.

Partial viewing time is saved on stop according to the Achievement Badges carry setting. An abrupt disconnect or client crash can lose the current sitting if the stop report never reaches Jellyfin. The player uses the server-probed duration when available and otherwise reports its own runtime estimate.

Tracking covers new playback in the AIOStream Stream page. External players opened via a copied URL and past watch history aren't imported. AIOStream items have their own IDs and appear under AIOStream in achievement statistics. They don't create Jellyfin library entries. Badges requiring library-only metadata or verified whole-series completion may not apply.
