using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using MusicHoarder.Api.Settings.Instance;

namespace MusicHoarder.Api.Tests.Settings.Instance;

/// <summary>
/// The catalog and the files that feed the operator layer. A non-blank catalog value in a file the app
/// ships, or a compose default the app does not know about, would read as every operator's pin.
/// </summary>
public partial class InstanceSettingsCatalogTests
{
    /// <summary>What the compose files inject when the operator set nothing: the current value, then those of earlier releases.</summary>
    private static readonly Dictionary<string, string[]> ComposeInjected = new()
    {
        ["MusicEnricher:SourceDirectory"] = ["/music/source"],
        ["MusicEnricher:DestinationDirectory"] = ["/music/destination"],
        ["MusicEnricher:DownloadDirectory"] = ["/data/downloads"],
        ["Resend:FromAddress"] = ["noreply@musichoarder.local"],
        ["QualityGrading:BaseUrl"] = ["https://openrouter.ai/api/v1"],
        ["QualityGrading:Model"] = ["qwen/qwen4-35b-a3b", "deepseek/deepseek-v4-flash"],
        ["LyricsTranscription:BaseUrl"] = ["https://api.groq.com/openai/v1"],
        ["LyricsTranscription:Model"] = ["whisper-large-v3"],
        ["LyricsTranscription:LlmModel"] = ["google/gemini-2.5-flash-lite"],
        ["LyricsTranslation:Model"] = ["google/gemini-3.8-flash", "google/gemini-2.5-flash"],
    };

    [Fact]
    public void Keys_and_compose_variables_are_unique_and_the_config_variable_is_the_key()
    {
        var all = InstanceSettingsCatalog.All;

        Assert.Equal(all.Count, all.Select(d => d.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(all.Count, all.Select(d => d.ComposeVariable).Distinct().Count());
        Assert.All(all, d => Assert.Equal(d.Key.Replace(":", "__"), d.ConfigVariable));
        Assert.All(all, d => Assert.Same(d, InstanceSettingsCatalog.Find(d.Key)));
        Assert.Null(InstanceSettingsCatalog.Find("No:Such"));
    }

    [Fact]
    public void Secrets_default_to_blank_and_have_no_baked_value()
    {
        foreach (var def in InstanceSettingsCatalog.All.Where(d => d.IsSecret))
        {
            Assert.Equal(string.Empty, def.Default);
            Assert.Empty(def.ComposeBakedValues);
        }
    }

    [Fact]
    public void Bare_api_defaults_stay_backwards_compatible_and_compose_baked_values_match_compose()
    {
        var withBaked = InstanceSettingsCatalog.All.Where(d => d.ComposeBakedValues.Count > 0).ToList();

        Assert.Equal(
            ComposeInjected.Keys.Order(),
            withBaked.Select(d => d.Key).Order());
        foreach (var def in withBaked)
            Assert.Equal(ComposeInjected[def.Key], def.ComposeBakedValues);

        // Bare API installs (no Compose env) must keep the pre-PR defaults so an install with only
        // LyricsTranscription__ApiKey keeps calling OpenAI with whisper-1.
        Assert.Equal("https://api.openai.com/v1", InstanceSettingsCatalog.Find("LyricsTranscription:BaseUrl")!.Default);
        Assert.Equal("whisper-1", InstanceSettingsCatalog.Find("LyricsTranscription:Model")!.Default);
        Assert.Equal("openai/gpt-4o-mini", InstanceSettingsCatalog.Find("QualityGrading:Model")!.Default);
    }

    [Fact]
    public void The_appsettings_files_hold_no_non_blank_catalog_key()
    {
        var files = Directory.GetFiles(Path.Combine(RepoRoot(), "MusicHoarder.Api"), "appsettings*.json");
        Assert.NotEmpty(files);

        foreach (var file in files)
        {
            var configuration = new ConfigurationBuilder().AddJsonFile(file).Build();
            foreach (var def in InstanceSettingsCatalog.All)
                Assert.True(string.IsNullOrWhiteSpace(configuration[def.Key]),
                    $"{Path.GetFileName(file)} holds a value for {def.Key}; it would read as a pin.");
        }
    }

    // The repo is public: a credential in a committed appsettings file is published for good.
    [Fact]
    public void The_appsettings_files_hold_no_credential()
    {
        foreach (var file in Directory.GetFiles(Path.Combine(RepoRoot(), "MusicHoarder.Api"), "appsettings*.json"))
        {
            var filled = new ConfigurationBuilder().AddJsonFile(file).Build().AsEnumerable()
                .Where(kv => kv.Key.StartsWith("ConnectionStrings:", StringComparison.OrdinalIgnoreCase)
                    || System.Text.RegularExpressions.Regex.IsMatch(
                        kv.Key.Split(':')[^1], "(Secret|Password|ApiKey|Token|SigningKey|ConnectionString)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                .Where(kv => !string.IsNullOrWhiteSpace(kv.Value))
                .Select(kv => kv.Key)
                .ToList();
            Assert.True(filled.Count == 0,
                $"{Path.GetFileName(file)} holds a value for {string.Join(", ", filled)}. This repo is public: credentials come from environment variables, AppHost parameters or user-secrets, never a tracked file.");
        }
    }

    [Fact]
    public void Every_committed_compose_file_passes_each_key_as_its_own_variable_with_at_most_a_known_baked_default()
    {
        var files = new[]
        {
            "docker-compose.yml",
            "MusicHoarder.AppHost/aspire-output/docker-compose.yaml",
            "MusicHoarder.AppHost/aspire-output-preview/docker-compose.yaml",
        };

        foreach (var relative in files)
        {
            var lines = File.ReadAllLines(Path.Combine(RepoRoot(), relative))
                .Select(l => ComposeLine().Match(l))
                .Where(m => m.Success)
                .ToDictionary(m => m.Groups["key"].Value.Replace("__", ":"), m => m.Groups["value"].Value, StringComparer.OrdinalIgnoreCase);

            foreach (var def in InstanceSettingsCatalog.All)
            {
                if (!lines.TryGetValue(def.Key, out var value))
                    continue;

                var match = ComposeValue().Match(value);
                Assert.True(match.Success, $"{relative}: {def.Key} is not passed as a ${{VAR}} reference.");
                Assert.Equal(def.ComposeVariable, match.Groups["var"].Value);

                var baked = match.Groups["default"].Value;
                if (baked.Length > 0)
                    Assert.True(def.ComposeBakedValues is [var current, ..] && current == baked,
                        $"{relative}: {def.Key} has a compose default that is not the app's current baked value, so it would read as a pin or resolve to another value.");
            }
        }
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "MusicHoarder.slnx")))
                return dir.FullName;
        throw new InvalidOperationException("The repository root was not found above the test binaries.");
    }

    [GeneratedRegex("""^\s+(?<key>\w+(?:__\w+)+):\s*"(?<value>.*)"\s*$""")]
    private static partial Regex ComposeLine();

    [GeneratedRegex("""^\$\{(?<var>[A-Z0-9_]+)(?::-(?<default>.*))?\}$""")]
    private static partial Regex ComposeValue();
}
