using System.Linq.Expressions;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Settings.Instance;

/// <summary>
/// The one registry of instance settings. Making another config value editable in the app is one
/// line here, plus making its readers read <c>IOptionsMonitor&lt;T&gt;.CurrentValue</c>.
/// </summary>
public static class InstanceSettingsCatalog
{
    private const SettingKind Text = SettingKind.Text, Url = SettingKind.Url, Email = SettingKind.Email, Secret = SettingKind.Secret, PathKind = SettingKind.Path;

    /// <summary>Order is display order within a group.</summary>
    public static readonly IReadOnlyList<SettingDefinition> All =
    [
        Def<MusicEnricherOptions>(MusicEnricherOptions.SectionName, o => o.SourceDirectory, PathKind, SettingGroup.Paths, "SOURCE_DIRECTORY",
            "/music/source"),
        Def<MusicEnricherOptions>(MusicEnricherOptions.SectionName, o => o.DestinationDirectory, PathKind, SettingGroup.Paths, "DESTINATION_DIRECTORY",
            "/music/destination"),
        Def<MusicEnricherOptions>(MusicEnricherOptions.SectionName, o => o.DownloadDirectory, PathKind, SettingGroup.Paths, "DOWNLOAD_DIRECTORY",
            "/data/downloads"),

        Def<MusicEnricherOptions>(MusicEnricherOptions.SectionName, o => o.AcoustIdApiKey, Secret, SettingGroup.AcoustId, "ACOUSTID_API_KEY"),

        Def<ResendOptions>(ResendOptions.SectionName, o => o.ApiKey, Secret, SettingGroup.Email, "RESEND_API_KEY"),
        Def<ResendOptions>(ResendOptions.SectionName, o => o.FromAddress, Email, SettingGroup.Email, "RESEND_FROM_ADDRESS",
            "noreply@musichoarder.local"),

        Def<QualityGradingOptions>(QualityGradingOptions.SectionName, o => o.ApiKey, Secret, SettingGroup.AiGrading, "QUALITY_GRADING_API_KEY"),
        Def<QualityGradingOptions>(QualityGradingOptions.SectionName, o => o.BaseUrl, Url, SettingGroup.AiGrading, "QUALITY_GRADING_BASE_URL",
            "https://openrouter.ai/api/v1"),
        Def<QualityGradingOptions>(QualityGradingOptions.SectionName, o => o.Model, Text, SettingGroup.AiGrading, "QUALITY_GRADING_MODEL",
            "qwen/qwen4-35b-a3b", "deepseek/deepseek-v4-flash"),

        Def<LyricsTranscriptionOptions>(LyricsTranscriptionOptions.SectionName, o => o.ApiKey, Secret, SettingGroup.Lyrics, "LYRICS_TRANSCRIPTION_API_KEY"),
        Def<LyricsTranscriptionOptions>(LyricsTranscriptionOptions.SectionName, o => o.BaseUrl, Url, SettingGroup.Lyrics, "LYRICS_TRANSCRIPTION_BASE_URL",
            "https://api.groq.com/openai/v1"),
        Def<LyricsTranscriptionOptions>(LyricsTranscriptionOptions.SectionName, o => o.Model, Text, SettingGroup.Lyrics, "LYRICS_TRANSCRIPTION_MODEL",
            "whisper-large-v3"),
        Def<LyricsTranscriptionOptions>(LyricsTranscriptionOptions.SectionName, o => o.LlmModel, Text, SettingGroup.Lyrics, "LYRICS_TRANSCRIPTION_LLM_MODEL",
            "google/gemini-2.5-flash-lite"),
        Def<LyricsTranscriptionOptions>(LyricsTranscriptionOptions.SectionName, o => o.GeminiApiKey, Secret, SettingGroup.Lyrics, "LYRICS_GEMINI_API_KEY"),
        Def<LyricsTranslationOptions>(LyricsTranslationOptions.SectionName, o => o.Model, Text, SettingGroup.Lyrics, "LYRICS_TRANSLATION_MODEL",
            "google/gemini-3.8-flash", "google/gemini-2.5-flash"),

        Def<NavidromeOptions>(NavidromeOptions.SectionName, o => o.BaseUrl, Url, SettingGroup.Navidrome, "NAVIDROME_URL"),
        Def<NavidromeOptions>(NavidromeOptions.SectionName, o => o.Username, Text, SettingGroup.Navidrome, "NAVIDROME_USERNAME"),
        Def<NavidromeOptions>(NavidromeOptions.SectionName, o => o.Password, Secret, SettingGroup.Navidrome, "NAVIDROME_PASSWORD"),

        Def<LastFmOptions>(LastFmOptions.SectionName, o => o.ApiKey, Secret, SettingGroup.LastFm, "LASTFM_API_KEY"),
        Def<LastFmOptions>(LastFmOptions.SectionName, o => o.ApiSecret, Secret, SettingGroup.LastFm, "LASTFM_API_SECRET"),
    ];

    private static readonly Dictionary<string, SettingDefinition> ByKey =
        All.ToDictionary(d => d.Key, StringComparer.Ordinal);

    /// <summary>
    /// Credentials paired with a configurable endpoint URL. A deployment-pinned credential locks its
    /// origin to the deployment's value; changing the origin of a saved credential requires entering
    /// a replacement credential (or clearing it) in the same save and is enforced at startup.
    /// </summary>
    public static readonly IReadOnlyList<CredentialOriginBinding> CredentialOriginBindings =
    [
        new(ByKey["QualityGrading:ApiKey"], ByKey["QualityGrading:BaseUrl"]),
        new(ByKey["LyricsTranscription:ApiKey"], ByKey["LyricsTranscription:BaseUrl"]),
        new(ByKey["Navidrome:Password"], ByKey["Navidrome:BaseUrl"]),
    ];

    /// <summary>Null for a key this build does not know, such as a row a newer build left.</summary>
    public static SettingDefinition? Find(string key) => ByKey.GetValueOrDefault(key);

    // The baked values above are what existing compose files inject via ${VAR:-default}. Three of
    // them (QualityGrading:Model, LyricsTranscription:BaseUrl and :Model) differ from the bare API
    // options defaults so bare installs keep OpenAI/whisper-1/gpt-4o-mini while compose installs keep
    // Groq/whisper-large-v3/qwen4-35b-a3b as their effective default when unpinned.
    // .env.example's RESEND_FROM_ADDRESS=auth@example.com is left out on purpose.
    private static SettingDefinition Def<TOptions>(string section, Expression<Func<TOptions, string>> property,
        SettingKind kind, SettingGroup group, string composeVariable, params string[] composeBaked)
        where TOptions : class, new()
        => SettingDefinition.Define(section, property, kind, group, composeVariable, composeBaked);
}

public sealed record CredentialOriginBinding(SettingDefinition Credential, SettingDefinition Origin);
