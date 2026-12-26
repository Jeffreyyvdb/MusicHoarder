using MusicHoarder.Api.Settings.Instance;

namespace MusicHoarder.Api.Settings;

/// <summary>
/// Path safety and overlap checks shared between runtime path validation (<see cref="Options.MusicEnricherOptionsValidator"/>),
/// the admin folder browser, and preflight checks.
/// </summary>
public static class LibraryPathValidator
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// Rejects blank paths, NUL characters, relative paths, and <c>.</c>/<c>..</c> traversal segments.
    /// </summary>
    public static bool IsSafeAbsolutePath(string? value) =>
        value is not null && SettingsEdit.IsSafeAbsolutePath(value);

    /// <summary>
    /// Normalizes a path and resolves symlinks on the path (or on its deepest existing ancestor when
    /// the leaf does not yet exist) so symlink aliases cannot bypass overlap or mount-root checks.
    /// </summary>
    public static string ResolveCanonicalPath(string path)
    {
        var full = Path.GetFullPath(path);
        var resolved = TryResolveExistingTarget(full);
        if (resolved is not null)
            return TrimTrailingSeparator(resolved);

        var tail = new Stack<string>();
        var cursor = full;
        while (!string.IsNullOrEmpty(cursor))
        {
            var parent = Path.GetDirectoryName(cursor);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, cursor, PathComparison))
                break;

            tail.Push(Path.GetFileName(cursor));
            cursor = parent;

            var ancestorResolved = TryResolveExistingTarget(cursor);
            if (ancestorResolved is not null)
            {
                var combined = ancestorResolved;
                while (tail.Count > 0)
                    combined = Path.Combine(combined, tail.Pop());
                return TrimTrailingSeparator(Path.GetFullPath(combined));
            }
        }

        return TrimTrailingSeparator(full);
    }

    /// <summary>
    /// True when <paramref name="first"/> and <paramref name="second"/> refer to the same directory
    /// or one lies inside the other (after resolving symlinks when present).
    /// </summary>
    public static bool PathsOverlap(string? first, string? second)
    {
        if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second))
            return false;
        if (!Path.IsPathFullyQualified(first) || !Path.IsPathFullyQualified(second))
            return false;

        var a = ResolveCanonicalPath(first);
        var b = ResolveCanonicalPath(second);
        return IsSameOrDescendant(a, b) || IsSameOrDescendant(b, a);
    }

    /// <summary>
    /// When <paramref name="allowedRoots"/> is non-empty, returns true only if the canonicalized
    /// <paramref name="path"/> is equal to or inside one of the canonicalized allowed roots.
    /// </summary>
    public static bool IsWithinAllowedRoots(string path, IReadOnlyList<string>? allowedRoots)
    {
        if (allowedRoots is null || allowedRoots.Count == 0)
            return true;

        var nonEmptyRoots = allowedRoots.Where(r => !string.IsNullOrWhiteSpace(r) && Path.IsPathFullyQualified(r)).ToList();
        if (nonEmptyRoots.Count == 0)
            return true;

        if (!IsSafeAbsolutePath(path))
            return false;

        var canonical = ResolveCanonicalPath(path);
        foreach (var root in nonEmptyRoots)
        {
            var canonicalRoot = ResolveCanonicalPath(root);
            if (IsSameOrDescendant(canonical, canonicalRoot))
                return true;
        }

        return false;
    }

    internal static bool IsSameOrDescendant(string candidate, string root)
    {
        var normCandidate = TrimTrailingSeparator(candidate);
        var normRoot = TrimTrailingSeparator(root);
        if (string.Equals(normCandidate, normRoot, PathComparison))
            return true;

        var rootPrefix = normRoot.EndsWith(Path.DirectorySeparatorChar)
            ? normRoot
            : normRoot + Path.DirectorySeparatorChar;
        return normCandidate.StartsWith(rootPrefix, PathComparison);
    }

    private static string? TryResolveExistingTarget(string fullPath)
    {
        try
        {
            if (Directory.Exists(fullPath))
            {
                var info = new DirectoryInfo(fullPath);
                var target = info.ResolveLinkTarget(returnFinalTarget: true);
                return target?.FullName ?? info.FullName;
            }

            if (File.Exists(fullPath))
            {
                var info = new FileInfo(fullPath);
                var target = info.ResolveLinkTarget(returnFinalTarget: true);
                return target?.FullName ?? info.FullName;
            }
        }
        catch
        {
            // Fall back to lexical normalization when the OS rejects stat/readlink.
        }

        return null;
    }

    private static string TrimTrailingSeparator(string path)
    {
        var root = Path.GetPathRoot(path);
        if (root is not null && string.Equals(path, root, PathComparison))
            return path;
        return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}
