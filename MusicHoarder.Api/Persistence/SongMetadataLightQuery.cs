using Microsoft.EntityFrameworkCore;

namespace MusicHoarder.Api.Persistence;

/// <summary>
/// Reads songs for read-only passes over the whole library that only compare names and identifiers
/// (the duplicate and split-album detectors behind the Inbox badges). Loading full entities made
/// each of those read tens of megabytes it never looked at, on every page load.
///
/// <para>
/// <see cref="WithOnly"/> reads the columns a <see cref="SongColumnSet"/> names and nothing else —
/// a fraction of the row for a pass that looks at a handful of fields — so a new column is
/// <b>not</b> read until it is named.
/// </para>
///
/// <para>
/// The projection is built from the EF model rather than written out. The entities it returns
/// are <b>detached and incomplete</b>: never attach or save one, and do not use it where the
/// caller reads a property that was left out (it comes back null or default).
/// </para>
/// </summary>
public static class SongMetadataLightQuery
{
    /// <summary>
    /// The same rows as <paramref name="query"/>, untracked, with only <paramref name="columns"/> read.
    /// </summary>
    public static IQueryable<SongMetadata> WithOnly(
        this IQueryable<SongMetadata> query, DbContext db, SongColumnSet columns) =>
        query.AsNoTracking().Select(columns.Projection(db));
}
