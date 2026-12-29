using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace MusicHoarder.Api.Library;

/// <summary>What a <see cref="LibraryPathTemplate"/> can name, in the words the template uses.</summary>
public enum LibraryPathField
{
    AlbumArtist,
    Artist,
    Album,
    Year,
    Disc,
    Track,
    Title,
}

/// <summary>
/// How a track's path in the destination is written, such as
/// <c>{albumartist}/[{year} - ]{album}/[{track} - ]{title}</c>. The last part is the file name, to which
/// the extension is added. A part in <c>[ ]</c> is left out when a value directly in it is missing.
/// <c>\[</c>, <c>\]</c>, <c>\{</c> and <c>\}</c> write those characters. <c>{track:000}</c> sets the
/// number of digits.
/// </summary>
/// <remarks>
/// An album is one folder to the album pages, the cover pass and the duplicate guards, so the folders must
/// name the album and its artist, and can use nothing that differs between the tracks of an album.
/// </remarks>
public sealed class LibraryPathTemplate
{
    public const int MaxLength = 300;

    /// <summary>File systems allow 255 bytes for one name. The builder's temporary names need some of them.</summary>
    private const int MaxNameBytes = 200;

    /// <summary>Leaves room for the values, so that cutting a long name never cuts them all away.</summary>
    private const int MaxTextBytes = 100;

    private static readonly LibraryPathField[] FolderFields = [LibraryPathField.AlbumArtist, LibraryPathField.Album, LibraryPathField.Year];
    private static readonly LibraryPathField[] NumberFields = [LibraryPathField.Disc, LibraryPathField.Track];

    private static readonly LibraryPathField[] SometimesMissing = [LibraryPathField.Year, LibraryPathField.Disc, LibraryPathField.Track];

    private abstract record Node;
    private sealed record Text(string Value) : Node;
    private sealed record Field(LibraryPathField Name, int Digits) : Node;
    private sealed record Optional(IReadOnlyList<Node> Nodes) : Node;

    private readonly IReadOnlyList<IReadOnlyList<Node>> _parts;

    private LibraryPathTemplate(string source, IReadOnlyList<IReadOnlyList<Node>> parts)
    {
        Source = source;
        _parts = parts;
        FoldersNameYear = parts.SkipLast(1).Any(p => Fields(p).Contains(LibraryPathField.Year));
        FoldersJoinArtistAndAlbum = !parts.SkipLast(1).Any(p => Fields(p, alsoOptional: false).Contains(LibraryPathField.AlbumArtist) && !Fields(p).Contains(LibraryPathField.Album));
        FileNamesTrack = Fields(parts[^1]).Contains(LibraryPathField.Track);
        FileNamesArtist = Fields(parts[^1]).Contains(LibraryPathField.Artist);
    }

    /// <summary>What MusicHoarder has always written.</summary>
    public static LibraryPathTemplate Default { get; } = Parse("{albumartist}/[{year} - ]{album}/[[{disc}-]{track} - ]{title}");

    /// <summary>The template as it was typed.</summary>
    public string Source { get; }

    public bool IsDefault => Source == Default.Source;

    /// <summary>What <see cref="Persistence.SongMetadata.LibraryPathTemplate"/> holds for a file named by this template.</summary>
    public string? Stored => IsDefault ? null : Source;

    /// <summary>Two albums of one artist with one name have their own folders only when the year is in them.</summary>
    public bool FoldersNameYear { get; }

    /// <summary>Whether artist and album share one name, so that "A" with "BC" and "AB" with "C" can get one folder.</summary>
    public bool FoldersJoinArtistAndAlbum { get; }

    public bool FileNamesTrack { get; }

    public bool FileNamesArtist { get; }

    /// <summary>An empty text is the default template.</summary>
    /// <exception cref="FormatException">The template is not valid. The message says why, for whoever typed it.</exception>
    public static LibraryPathTemplate Parse(string? source)
        => TryParse(source, out var template, out var error) ? template : throw new FormatException(error);

    public static bool TryParse(
        string? source, [NotNullWhen(true)] out LibraryPathTemplate? template, [NotNullWhen(false)] out string? error)
    {
        template = null;
        source = source?.Trim();
        if (string.IsNullOrEmpty(source))
        {
            template = Default;
            error = null;
            return true;
        }

        try
        {
            if (source.Length > MaxLength)
                throw new FormatException($"The template can have at most {MaxLength} characters.");
            var parts = new Parser(source).Parts();
            Check(parts);
            template = new LibraryPathTemplate(source, parts);
            error = null;
            return true;
        }
        catch (FormatException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// The folders and the file name without its extension. <paramref name="valueOf"/> gives a value that is
    /// safe in a name, or null when the track has none.
    /// </summary>
    public IReadOnlyList<string> Render(Func<LibraryPathField, string?> valueOf)
    {
        var names = new List<string>(_parts.Count);
        foreach (var part in _parts)
        {
            var name = new StringBuilder();
            Append(name, part, valueOf);
            if (IsDefault)
            {
                // Tidied up, a name could differ from the one that existing libraries have.
                names.Add(name.ToString());
                continue;
            }
            var text = CutToBytes(name.ToString().Trim());
            // A folder whose parts in [ ] were all left out. Only dots is a way to another folder, not a name.
            if (text.Length > 0)
                names.Add(text.All(c => c == '.') ? "_" : text);
        }
        return names;
    }

    // False when a value is missing. Only a part in [ ] can miss one: Check sees to that.
    private static bool Append(StringBuilder to, IReadOnlyList<Node> nodes, Func<LibraryPathField, string?> valueOf)
    {
        foreach (var node in nodes)
        {
            switch (node)
            {
                case Text text:
                    to.Append(text.Value);
                    break;
                case Field field:
                    if (valueOf(field.Name) is not { Length: > 0 } value)
                        return false;
                    to.Append(value.PadLeft(field.Digits, '0'));
                    break;
                case Optional optional:
                    var start = to.Length;
                    if (!Append(to, optional.Nodes, valueOf))
                        to.Length = start;
                    break;
            }
        }
        return true;
    }

    private static string CutToBytes(string name)
    {
        if (Encoding.UTF8.GetByteCount(name) <= MaxNameBytes)
            return name;
        var bytes = 0;
        var cut = new StringBuilder();
        foreach (var rune in name.EnumerateRunes())
        {
            bytes += rune.Utf8SequenceLength;
            if (bytes > MaxNameBytes)
                break;
            cut.Append(rune);
        }
        return cut.ToString().TrimEnd();
    }

    private static IEnumerable<LibraryPathField> Fields(IEnumerable<Node> nodes, bool alsoOptional = true)
        => nodes.SelectMany(n => n switch
        {
            Field field => [field.Name],
            Optional optional when alsoOptional => Fields(optional.Nodes),
            _ => Enumerable.Empty<LibraryPathField>(),
        });

    private static void Check(IReadOnlyList<IReadOnlyList<Node>> parts)
    {
        var folders = parts.SkipLast(1).ToList();
        if (parts.Any(p => p.Count == 0))
            throw new FormatException("A folder or file name is empty. Remove the extra “/”.");
        foreach (var part in parts)
        {
            if (Encoding.UTF8.GetByteCount(Texts(part)) > MaxTextBytes)
                throw new FormatException("A folder or file name has too much fixed text. Shorten it.");
            if (!Fields(part).Any() && string.Concat(part.OfType<Text>().Select(t => t.Value)).Trim().All(c => c == '.'))
                throw new FormatException("A folder cannot be named with only dots or spaces.");
        }
        if (folders.SelectMany(f => Fields(f)).Except(FolderFields).Cast<LibraryPathField?>().FirstOrDefault() is { } perTrack)
        {
            throw new FormatException(
                $"{Written(perTrack)} can only be in the file name, so that the tracks of an album stay in one folder.");
        }
        foreach (var bare in parts.SelectMany(p => Fields(p, alsoOptional: false)).Where(SometimesMissing.Contains))
        {
            throw new FormatException($"Not every track has a {(bare == LibraryPathField.Track ? "track number" : bare.ToString().ToLowerInvariant())}. Put {Written(bare)} in [ ], such as [{Written(bare)} - ].");
        }
        var always = folders.SelectMany(f => Fields(f, alsoOptional: false)).ToList();
        foreach (var needed in new[] { LibraryPathField.AlbumArtist, LibraryPathField.Album })
        {
            if (!always.Contains(needed))
                throw new FormatException($"The folders need {Written(needed)}, outside [ ], so that every album has its own folder.");
        }
        if (!Fields(parts[^1], alsoOptional: false).Contains(LibraryPathField.Title))
            throw new FormatException($"The file name needs {Written(LibraryPathField.Title)}, outside [ ].");
    }

    private static string Texts(IEnumerable<Node> nodes)
        => string.Concat(nodes.Select(n => n switch { Text text => text.Value, Optional optional => Texts(optional.Nodes), _ => "" }));

    private static string Written(LibraryPathField field) => $"{{{field.ToString().ToLowerInvariant()}}}";

    private sealed class Parser(string source)
    {
        private const string Forbidden = "\\:*?\"<>|";
        private int _at;

        public List<IReadOnlyList<Node>> Parts()
        {
            var parts = new List<IReadOnlyList<Node>>();
            while (true)
            {
                parts.Add(Nodes(inOptional: false));
                if (_at == source.Length)
                    return parts;
                _at++; // the "/"
            }
        }

        private List<Node> Nodes(bool inOptional)
        {
            var nodes = new List<Node>();
            var text = new StringBuilder();
            while (_at < source.Length)
            {
                var c = source[_at];
                if (c == '/' && !inOptional || c == ']' && inOptional)
                    break;
                _at++;
                switch (c)
                {
                    case '\\' when _at < source.Length && "[]{}".Contains(source[_at]):
                        text.Append(source[_at++]);
                        break;
                    case '{':
                        Flush();
                        nodes.Add(FieldAt());
                        break;
                    case '[':
                        Flush();
                        nodes.Add(OptionalAt());
                        break;
                    case '/':
                        throw new FormatException("A “/” cannot be inside [ ].");
                    case ']':
                        throw new FormatException("There is a ] without a [ before it. Write \\] for the character itself.");
                    case '}':
                        throw new FormatException("There is a } without a { before it. Write \\} for the character itself.");
                    case var _ when Forbidden.Contains(c) || char.IsControl(c):
                        throw new FormatException($"“{c}” cannot be used in a file or folder name.");
                    default:
                        text.Append(c);
                        break;
                }
            }
            Flush();
            return nodes;

            void Flush()
            {
                if (text.Length > 0)
                    nodes.Add(new Text(text.ToString()));
                text.Clear();
            }
        }

        private Optional OptionalAt()
        {
            var nodes = Nodes(inOptional: true);
            if (_at == source.Length)
                throw new FormatException("A [ is never closed with a ].");
            _at++;
            if (!Fields(nodes, alsoOptional: false).Any())
                throw new FormatException("A part in [ ] needs a value such as {year}. Write \\[ and \\] for the characters themselves.");
            return new Optional(nodes);
        }

        private Field FieldAt()
        {
            var end = source.IndexOf('}', _at);
            if (end < 0)
                throw new FormatException("A { is never closed with a }.");
            var written = source[_at..end];
            _at = end + 1;
            var (name, digits) = written.Split(':', 2) is [var before, var after] ? (before, after) : (written, null);
            if (!Enum.GetNames<LibraryPathField>().Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                throw new FormatException(
                    $"{{{written}}} is not known. Use {string.Join(", ", Enum.GetValues<LibraryPathField>().Select(Written))}.");
            }
            var field = Enum.Parse<LibraryPathField>(name, ignoreCase: true);
            if (digits is null)
                return new Field(field, field == LibraryPathField.Track ? 2 : 1);
            if (!NumberFields.Contains(field) || digits.Length is 0 or > 4 || digits.Any(c => c != '0'))
                throw new FormatException("Digits are written as zeros, for {track} and {disc} only, such as {track:000}.");
            return new Field(field, digits.Length);
        }
    }
}
