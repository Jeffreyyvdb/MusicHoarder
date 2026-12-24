using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Providers;

namespace MusicHoarder.Api.Enrichment;

/// <summary>The generated pronunciation + translation documents, ready to store on the song.</summary>
public record LyricsTranslationResult(
    string? RomanizedSynced,
    string? RomanizedPlain,
    string? TranslatedSynced,
    string? TranslatedPlain,
    string? LanguageCode,
    string Model);

public interface ILyricsTranslationService
{
    bool IsConfigured { get; }

    /// <summary>True when credentials + model are present AND the <c>lyrics:ai-translation</c> module is enabled at runtime.</summary>
    Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(IsConfigured);

    /// <summary>
    /// Generates a per-line pronunciation guide (romanization) and English translation of the given
    /// lyrics via the configured LLM. Prefers the synced (LRC) input so timestamps can be preserved;
    /// falls back to plain lyrics (untimed output). Throws on any failure — the caller records the error.
    /// </summary>
    Task<LyricsTranslationResult> TranslateAsync(
        string? syncedLyrics, string? plainLyrics, string? artist, string? title, CancellationToken ct);
}

/// <summary>
/// On-demand lyrics pronunciation + translation over the OpenRouter endpoint/key configured under
/// <see cref="QualityGradingOptions"/> (BaseUrl + ApiKey) with its own cheap multilingual model
/// (<see cref="LyricsTranslationOptions.Model"/>) and reasoning off — same credential pattern as
/// <see cref="LlmLyricsAligner"/>. The LLM only ever sees numbered text lines (timestamps stripped);
/// code re-attaches the original LRC tags via <see cref="TranslatedLyricsAssembler"/>, so timing can
/// never be corrupted by the model. Every chunk must return exactly one entry per input line, or the
/// explicit all-English reply (<c>"en"</c> with an empty array), or the whole generation fails — a
/// misaligned document is worse than none.
/// </summary>
public sealed class LyricsTranslationService(
    HttpClient httpClient,
    IOptionsMonitor<QualityGradingOptions> openRouter,
    IOptionsMonitor<LyricsTranslationOptions> options,
    ILogger<LyricsTranslationService> logger,
    IProviderRegistry? providerRegistry = null) : ILyricsTranslationService
{
    public bool IsConfigured
    {
        get
        {
            var creds = openRouter.CurrentValue;
            var opts = options.CurrentValue;
            return opts.Enabled
                && creds.HasCredentials
                && !string.IsNullOrWhiteSpace(opts.Model);
        }
    }

    public Task<bool> IsAvailableAsync(CancellationToken ct = default) =>
        IsAvailableForAsync(openRouter.CurrentValue, options.CurrentValue, ct);

    // Judged against the one snapshot a translation then sends with, so the check and the
    // request cannot see different credentials across a settings save.
    private async Task<bool> IsAvailableForAsync(
        QualityGradingOptions creds, LyricsTranslationOptions opts, CancellationToken ct)
    {
        if (!creds.HasCredentials || string.IsNullOrWhiteSpace(opts.Model))
            return false;
        return providerRegistry is null
            ? opts.Enabled
            : await providerRegistry.IsEnabledAsync(ProviderModuleIds.LyricsAiTranslation, ct).ConfigureAwait(false);
    }

    public async Task<LyricsTranslationResult> TranslateAsync(
        string? syncedLyrics, string? plainLyrics, string? artist, string? title, CancellationToken ct)
    {
        var creds = openRouter.CurrentValue;
        var opts = options.CurrentValue;
        if (!await IsAvailableForAsync(creds, opts, ct).ConfigureAwait(false))
            throw new InvalidOperationException("Lyrics translation is disabled or not configured.");

        var source = !string.IsNullOrWhiteSpace(syncedLyrics)
            ? TranslatedLyricsAssembler.Parse(syncedLyrics)
            : TranslatedLyricsAssembler.Parse(plainLyrics ?? string.Empty);
        if (source.Count == 0)
            throw new InvalidOperationException("No lyric lines to translate.");

        var model = opts.Model;

        string? language = null;
        var romanized = new List<string>(source.Count);
        var translated = new List<string>(source.Count);

        for (var offset = 0; offset < source.Count; offset += opts.ChunkSize)
        {
            var chunk = source.Skip(offset).Take(opts.ChunkSize).Select(l => l.Text).ToList();
            var response = await TranslateChunkAsync(chunk, artist, title, language, creds, opts, ct);

            // "en" only says this chunk is English, so any other language a chunk reports names the song.
            var chunkLanguage = response.Language?.Trim().ToLowerInvariant();
            if ((language is null or "en") && !string.IsNullOrEmpty(chunkLanguage))
                language = chunkLanguage;

            // All-English chunk: nothing to translate here, but another chunk may still need it.
            if (chunkLanguage == "en" && response.Lines is { Count: 0 })
            {
                romanized.AddRange(chunk);
                translated.AddRange(chunk);
                continue;
            }

            if (response.Lines is null || response.Lines.Count != chunk.Count)
                throw new InvalidOperationException(
                    $"Translation LLM returned {response.Lines?.Count ?? 0} lines for a {chunk.Count}-line chunk; refusing a misaligned result.");

            for (var i = 0; i < chunk.Count; i++)
            {
                var line = response.Lines[i];
                if (line.Index != i)
                    throw new InvalidOperationException(
                        $"Translation LLM returned out-of-order line index {line.Index} (expected {i}); refusing a misaligned result.");
                romanized.Add(string.IsNullOrWhiteSpace(line.Pronunciation) ? chunk[i] : line.Pronunciation.Trim());
                translated.Add(string.IsNullOrWhiteSpace(line.Translation) ? chunk[i] : line.Translation.Trim());
            }
        }

        // An all-English song ends up as verbatim copies, whether its chunks came back empty or as
        // per-line passthrough; storing those would surface a pointless toggle, so drop them.
        if (language == "en"
            && romanized.SequenceEqual(source.Select(l => l.Text))
            && translated.SequenceEqual(source.Select(l => l.Text)))
        {
            return new LyricsTranslationResult(null, null, null, null, "en", model);
        }

        var (romSynced, romPlain) = TranslatedLyricsAssembler.Assemble(source, romanized);
        var (trSynced, trPlain) = TranslatedLyricsAssembler.Assemble(source, translated);
        return new LyricsTranslationResult(romSynced, romPlain, trSynced, trPlain, language, model);
    }

    private async Task<ChunkResponse> TranslateChunkAsync(
        IReadOnlyList<string> lines, string? artist, string? title, string? knownLanguage,
        QualityGradingOptions creds, LyricsTranslationOptions opts, CancellationToken ct)
    {
        const string system =
            "You help an English speaker learn to sing songs in other languages. For EACH numbered lyric " +
            "line you return two things:\n" +
            "1. \"r\" — a pronunciation guide an English speaker can sing from, matching the source " +
            "language's convention: Arabic → Arabizi chat alphabet (Latin letters with numerals: 3 for ain, " +
            "7 for haa, 2 for hamza, 5 for khaa, ...); Mandarin → Hanyu Pinyin with tone marks; Japanese → " +
            "Hepburn romaji; Korean → Revised Romanization; Russian/other Cyrillic → practical romanization; " +
            "languages already in Latin script (Spanish, French, Italian, ...) → an English phonetic " +
            "respelling with stressed syllables in CAPS (e.g. Spanish \"quiero\" → \"KYEH-roh\"). Keep the " +
            "line's word order and rhythm so it can be sung along.\n" +
            "2. \"t\" — a natural English translation of the line.\n" +
            "Lines that are already English: return the line unchanged for both \"r\" and \"t\".\n" +
            "The lines may be only one part of a song; judge just the numbered lines you are given.\n" +
            "If EVERY given line is in English, return {\"language\":\"en\",\"lines\":[]} instead, even when the " +
            "rest of the song is in another language.\n" +
            "Otherwise \"language\" is the ISO 639-1 code of the main non-English language in the given lines.\n" +
            "Return ONLY JSON: {\"language\":\"xx\",\"lines\":[{\"i\":<line number>,\"r\":\"...\",\"t\":\"...\"}]} " +
            "with exactly one entry per input line, in order, using the given line numbers.";

        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(artist) || !string.IsNullOrWhiteSpace(title))
            sb.Append("Song: ").Append(artist).Append(" — ").Append(title).Append('\n');
        if (!string.IsNullOrWhiteSpace(knownLanguage) && knownLanguage != "en")
            sb.Append("Non-English language found in earlier lines of this song: ").Append(knownLanguage).Append('\n');
        sb.Append("LYRIC LINES (number then a tab then the text):\n");
        for (var i = 0; i < lines.Count; i++)
            sb.Append(i).Append('\t').Append(lines[i]).Append('\n');

        var content = await CompleteRawAsync(system, sb.ToString(), creds, opts, ct);
        var json = OpenRouterChatHelper.ExtractJson(content)
            ?? throw new InvalidOperationException("Translation LLM returned no JSON payload.");

        try
        {
            return JsonSerializer.Deserialize<ChunkResponse>(json, OpenRouterChatHelper.Json)
                ?? throw new InvalidOperationException("Translation LLM returned an empty JSON payload.");
        }
        catch (JsonException)
        {
            // A truncated array can be re-closed, but the count check in the caller will still reject it —
            // salvage only helps diagnose (the parse error becomes a clearer count-mismatch error).
            var repaired = OpenRouterChatHelper.RepairTruncatedArrayJson(json)
                ?? throw new InvalidOperationException("Translation LLM returned unparseable JSON.");
            logger.LogWarning("Translation LLM JSON was truncated; recovered the complete lines.");
            return JsonSerializer.Deserialize<ChunkResponse>(repaired, OpenRouterChatHelper.Json)
                ?? throw new InvalidOperationException("Translation LLM returned an empty JSON payload.");
        }
    }

    /// <summary>POSTs a JSON chat-completion to the OpenRouter endpoint with reasoning OFF (fast path).</summary>
    private async Task<string?> CompleteRawAsync(
        string system, string user, QualityGradingOptions creds, LyricsTranslationOptions opts, CancellationToken ct)
    {
        var result = await OpenRouterChatHelper.SendJsonChatAsync(
            httpClient,
            creds,
            opts.Model,
            system,
            user,
            opts.MaxOutputTokens,
            TimeSpan.FromSeconds(opts.TimeoutSeconds),
            ct);
        if (!result.IsSuccess)
        {
            // Never log the Authorization header; the URL/body carry no secret.
            logger.LogWarning("Lyrics translation LLM ({Model}) failed: {Status} {Body}",
                opts.Model, (int)result.StatusCode, OpenRouterChatHelper.Truncate(result.ErrorBody ?? string.Empty, 300));
            throw new InvalidOperationException(
                $"Translation LLM request failed with HTTP {(int)result.StatusCode}.");
        }

        return result.Content;
    }

    // --- response DTOs ---

    private sealed record ChunkResponse(
        [property: JsonPropertyName("language")] string? Language,
        [property: JsonPropertyName("lines")] List<ChunkLine>? Lines);

    private sealed record ChunkLine(
        [property: JsonPropertyName("i")] int Index,
        [property: JsonPropertyName("r")] string? Pronunciation,
        [property: JsonPropertyName("t")] string? Translation);
}
