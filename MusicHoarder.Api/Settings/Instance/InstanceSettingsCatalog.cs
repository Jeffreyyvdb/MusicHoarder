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
    private const SettingKind Text = SettingKind.Text, Url = SettingKind.Url, Email = SettingKind.Email, Secret = SettingKind.Secret;

    /// <summary>Order is display order within a group.</summary>
    public static readonly IReadOnlyList<SettingDefinition> All =
    [
        Def<MusicEnricherOptions>(MusicEnricherOptions.SectionName, o => o.AcoustIdApiKey, Secret, SettingGroup.AcoustId, "ACOUSTID_API_KEY"),

        Def<ResendOptions>(ResendOptions.SectionName, o => o.ApiKey, Secret, SettingGroup.Email, "RESEND_API_KEY"),
        Def<ResendOptions>(ResendOptions.SectionName, o => o.FromAddress, Email, SettingGroup.Email, "RESEND_FROM_ADDRESS",
            "noreply@musichoarder.local"),

        Def<QualityGradingOptions>(QualityGradingOptions.SectionName, o => o.ApiKey, Secret, SettingGroup.AiGrading, "QUALITY_GRADING_API_KEY"),
        Def<QualityGradingOptions>(QualityGradingOptions.SectionName, o => o.BaseUrl, Url, SettingGroup.AiGrading, "QUALITY_GRADING_BASE_URL",
            "https://openrouter.ai/api/v1"),
        Def<QualityGradingOptions>(QualityGradingOptions.SectionName, o => o.Model, Text, SettingGroup.AiGrading, "QUALITY_GRADING_MODEL",
            "deepseek/deepseek-v4-flash"),

        Def<LyricsTranscriptionOptions>(LyricsTranscriptionOptions.SectionName, o => o.ApiKey, Secret, SettingGroup.Lyrics, "LYRICS_TRANSCRIPTION_API_KEY"),
        Def<LyricsTranscriptionOptions>(LyricsTranscriptionOptions.SectionName, o => o.BaseUrl, Url, SettingGroup.Lyrics, "LYRICS_TRANSCRIPTION_BASE_URL",
            "https://api.groq.com/openai/v1"),
        Def<LyricsTranscriptionOptions>(LyricsTranscriptionOptions.SectionName, o => o.Model, Text, SettingGroup.Lyrics, "LYRICS_TRANSCRIPTION_MODEL",
            "whisper-large-v3"),
        Def<LyricsTranscriptionOptions>(LyricsTranscriptionOptions.SectionName, o => o.LlmModel, Text, SettingGroup.Lyrics, "LYRICS_TRANSCRIPTION_LLM_MODEL",
            "google/gemini-2.5-flash-lite"),
        Def<LyricsTranslationOptions>(LyricsTranslationOptions.SectionName, o => o.Model, Text, SettingGroup.Lyrics, "LYRICS_TRANSLATION_MODEL",
            "google/gemini-2.5-flash"),

        Def<NavidromeOptions>(NavidromeOptions.SectionName, o => o.BaseUrl, Url, SettingGroup.Navidrome, "NAVIDROME_URL"),
        Def<NavidromeOptions>(NavidromeOptions.SectionName, o => o.Username, Text, SettingGroup.Navidrome, "NAVIDROME_USERNAME"),
        Def<NavidromeOptions>(NavidromeOptions.SectionName, o => o.Password, Secret, SettingGroup.Navidrome, "NAVIDROME_PASSWORD"),
    ];

    private static readonly Dictionary<string, SettingDefinition> ByKey =
        All.ToDictionary(d => d.Key, StringComparer.Ordinal);

    /// <summary>Null for a key this build does not know, such as a row a newer build left.</summary>
    public static SettingDefinition? Find(string key) => ByKey.GetValueOrDefault(key);

    // The baked values above are what older compose files inject. "openai/gpt-4o-mini" (the compose
    // default of May 2026) and .env.example's RESEND_FROM_ADDRESS=auth@example.com are left out on
    // purpose: neither equals today's effective default, so reading them as "unset" would move
    // someone's effective value.
    private static SettingDefinition Def<TOptions>(string section, Expression<Func<TOptions, string>> property,
        SettingKind kind, SettingGroup group, string composeVariable, params string[] composeBaked)
        where TOptions : class, new()
        => SettingDefinition.Define(section, property, kind, group, composeVariable, composeBaked);
}
