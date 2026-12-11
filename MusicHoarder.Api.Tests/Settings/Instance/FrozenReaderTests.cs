using System.Text.RegularExpressions;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Settings.Instance;

namespace MusicHoarder.Api.Tests.Settings.Instance;

/// <summary>
/// A saved setting reaches a reader only if the reader asks for the current value each time.
/// <c>IOptions&lt;T&gt;.Value</c> is read once per process, so a catalog setting read that way would
/// keep its boot value until the next restart. Derived from the catalog, so adding a setting lists
/// every reader that has to move. <c>Program.cs</c> is exempt: its startup banner runs once, after
/// the saved settings are loaded.
/// </summary>
public class FrozenReaderTests
{
    [Fact]
    public void No_catalog_options_type_is_read_through_a_frozen_options_object_except_where_a_snapshot_is_meant()
    {
        var offenders = new List<string>();
        foreach (var (path, text) in SourceFiles())
        {
            // MusicEnricherOptions is injected in over a hundred places for settings the catalog does
            // not hold; for it, only a file that reads a catalog property is a frozen reader.
            foreach (var type in InstanceSettingsCatalog.All.Select(d => d.OptionsType).Distinct())
            {
                if (!Regex.IsMatch(text, $@"\bIOptions\s*<\s*{type.Name}\s*>"))
                    continue;

                var properties = InstanceSettingsCatalog.All.Where(d => d.OptionsType == type).Select(d => d.PropertyName);
                if (type != typeof(MusicEnricherOptions) || properties.Any(p => Regex.IsMatch(text, $@"\.{p}\b")))
                    offenders.Add($"{path}: {type.Name}");
            }
        }

        Assert.True(offenders.Count == 0,
            "Read these through IOptionsMonitor<T>.CurrentValue so a saved setting reaches them: " + string.Join("; ", offenders));
    }

    private static IEnumerable<(string Path, string Text)> SourceFiles()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "MusicHoarder.slnx")))
            root = root.Parent;
        Assert.NotNull(root);

        var api = Path.Combine(root.FullName, "MusicHoarder.Api");
        var skipped = new[] { $"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", $"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}" };
        foreach (var file in Directory.EnumerateFiles(api, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(api, file);
            if (skipped.Any(file.Contains) || relative == "Program.cs" || relative.StartsWith("Settings" + Path.DirectorySeparatorChar + "Instance", StringComparison.Ordinal))
                continue;
            yield return (relative, File.ReadAllText(file));
        }
    }
}
