namespace Jellyfin.Plugin.AioStream;

/// <summary>What to save on a user's AniList entry after an episode was watched (see <see cref="For"/>).</summary>
/// <param name="Progress">Episodes watched.</param>
/// <param name="Status">AniList's list status: CURRENT, REPEATING or COMPLETED.</param>
/// <param name="Started">Set the start date (the entry is new or only planned).</param>
/// <param name="Finished">Set the finish date (the last episode).</param>
public sealed record AniListSave(int Progress, string Status, bool Started, bool Finished)
{
    /// <summary>
    /// For episode <paramref name="episode"/> watched, given the user's entry (<paramref name="status"/> null when
    /// it isn't on their list): null leaves the entry as it is. A completed entry is left alone (rewatches aren't
    /// counted), and progress never goes down.
    /// </summary>
    public static AniListSave? For(string? status, int progress, int? episodes, int episode)
    {
        if (status == "COMPLETED" || episode <= progress)
        {
            return null;
        }

        int watched = episodes is int count && count > 0 ? Math.Min(episode, count) : episode;
        bool last = episodes is int total && total > 0 && watched >= total;
        return new AniListSave(
            watched,
            last ? "COMPLETED" : status == "REPEATING" ? "REPEATING" : "CURRENT",
            status is null or "PLANNING",
            last);
    }
}
