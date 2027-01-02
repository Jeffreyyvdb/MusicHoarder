namespace MusicHoarder.Api.Download;

/// <summary>
/// Which videos an account other than the library owner may get through the instance's cookies, by the
/// <c>availability</c> yt-dlp reports. The cookies can open their owner's private videos, so everything
/// read with them for somebody else passes this rule: catalog playback, link lookups and downloads.
/// </summary>
internal static class YouTubeVisibility
{
    // needs_auth is an age limit, which any account passes.
    private static readonly string[] Open = ["public", "unlisted", "needs_auth"];

    /// <summary>False for what yt-dlp could not tell (null, or "NA" when printed).</summary>
    public static bool IsOpenToEverybody(string? availability) => Open.Contains(availability, StringComparer.Ordinal);

    /// <summary>
    /// Makes yt-dlp skip any other video before it downloads something: it then exits 0 without printing or
    /// writing anything. A filter in the operator's own arguments widens this one, so the caller still has to
    /// check the availability that was printed.
    /// </summary>
    public static void AddFilters(ICollection<string> arguments)
    {
        foreach (var availability in Open)
        {
            arguments.Add("--match-filters");
            arguments.Add($"availability={availability}");
        }
    }
}
