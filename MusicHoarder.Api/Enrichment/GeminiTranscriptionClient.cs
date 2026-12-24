using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Quality;

namespace MusicHoarder.Api.Enrichment;

/// <summary>
/// Transcribes a whole song with Google's Gemini Transcribe, for the songs whose words nobody has written down.
/// Whisper is primed with the official lyrics when a song has them; without them its own words are what people
/// read, and on sung audio Gemini gets fewer of those wrong.
///
/// It only ever replaces a Whisper run. Every failure, and an answer too short to be a sung song, gives null,
/// and the caller asks Whisper instead. Google refuses many requests as overloaded, and over an instrumental
/// Gemini writes the odd "Ah!", so neither "failed" nor "nobody sang" may rest on this answer alone.
/// </summary>
public sealed class GeminiTranscriptionClient(
    HttpClient httpClient,
    IOptionsMonitor<LyricsTranscriptionOptions> options,
    IProviderRegistry providerRegistry,
    ILogger<GeminiTranscriptionClient> logger)
{
    public const string Model = "gemini-transcribe-1";

    private const string Url = "https://generativelanguage.googleapis.com/v1beta/interactions";

    /// <summary>A song takes a few seconds, so a request running this long is not coming back.</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private static readonly string[] WordTimes = ["word"];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The words heard in <paramref name="mp3Path"/>, or null when Whisper should be asked instead.</summary>
    public async Task<Transcript?> TryTranscribeAsync(string mp3Path, CancellationToken ct)
    {
        var opts = options.CurrentValue;
        if (string.IsNullOrWhiteSpace(opts.GeminiApiKey)
            || !await providerRegistry.IsEnabledAsync(ProviderModuleIds.LyricsGeminiTranscription, ct))
            return null;

        try
        {
            var audio = Convert.ToBase64String(await File.ReadAllBytesAsync(mp3Path, ct));
            for (var attempt = 0; ; attempt++)
            {
                using var response = await SendAsync(audio, opts.GeminiApiKey, ct);
                if (response.IsSuccessStatusCode)
                    return Read(await response.Content.ReadFromJsonAsync<Interaction>(Json, ct));

                if (attempt < opts.MaxRetries && RetryingJsonPost.IsRetryableStatus(response.StatusCode))
                {
                    await Task.Delay(LyricsTranscriptionService.ComputeBackoff(attempt), ct);
                    continue;
                }

                logger.LogWarning(
                    "Gemini transcription refused ({Status}); using Whisper. {Body}",
                    (int)response.StatusCode,
                    LyricsTranscriptionService.Truncate(await response.Content.ReadAsStringAsync(ct), 300));
                return null;
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Gemini transcription failed; using Whisper.");
            return null;
        }
    }

    private async Task<HttpResponseMessage> SendAsync(string audio, string apiKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Url)
        {
            Content = JsonContent.Create(new
            {
                model = Model,
                store = false,
                input = new[] { new { type = "audio", data = audio, mime_type = "audio/mp3" } },
                generation_config = new
                {
                    transcription_config = new
                    {
                        mode = new { type = "verbatim", timestamp_granularities = WordTimes },
                    },
                },
            }),
        };
        request.Headers.Add("x-goog-api-key", apiKey);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        return await httpClient.SendAsync(request, timeout.Token);
    }

    private Transcript? Read(Interaction? interaction)
    {
        var content = interaction?.Steps?.SelectMany(s => s.Content ?? []).ToList() ?? [];
        var words = content
            .SelectMany(c => c.Annotations ?? [])
            .Where(a => a.Type == "word_info" && !string.IsNullOrWhiteSpace(a.Text))
            .Select(a => (Text: a.Text!.Trim(), Start: Seconds(a.StartOffset), End: Seconds(a.EndOffset)))
            .Where(w => w.Start is not null && w.End is not null)
            .Select(w => new TimedWord(w.Text, w.Start!.Value, w.End!.Value))
            .ToList();

        if (interaction?.Status != "completed"
            || words.Sum(w => w.Word.Count(char.IsLetter)) < LyricsTimingCheckService.MinHeardLetters)
        {
            logger.LogInformation(
                "Gemini transcription gave {Words} timed words (status {Status}); using Whisper.",
                words.Count, interaction?.Status);
            return null;
        }

        return new Transcript(Model, string.Concat(content.Select(c => c.Text)), words, []);
    }

    /// <summary>An offset as the API writes it: seconds with an "s" behind them, such as "16.180s".</summary>
    private static double? Seconds(string? offset)
        => double.TryParse(offset?.TrimEnd('s'), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ? seconds : null;

    private sealed record Interaction(string? Status, List<Step>? Steps);

    private sealed record Step(List<StepContent>? Content);

    private sealed record StepContent(string? Text, List<Annotation>? Annotations);

    private sealed record Annotation(
        string? Type,
        string? Text,
        [property: JsonPropertyName("start_offset")] string? StartOffset,
        [property: JsonPropertyName("end_offset")] string? EndOffset);
}
