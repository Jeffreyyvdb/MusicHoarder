using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Quality;
using MusicHoarder.Api.RateLimiting;

namespace MusicHoarder.Api.Enrichment;

/// <summary>Result of transcribing a song's audio: a synced LRC + a plain transcript + the model used.</summary>
/// <param name="AlignedToReference">
/// True when the LRC carries the song's <b>official</b> lyric text re-timed against the audio (the
/// reference lyrics were resolved AND an aligner placed them successfully) — i.e. the same words as
/// LRCLIB with better timestamps. False when the lines are the transcript's own guess at the words,
/// which must never silently replace curated lyrics. Callers use this to decide whether promoting
/// the transcription to the display/file default is safe.
/// </param>
/// <param name="ReferenceLrclibId">
/// The LRCLIB entry the transcriber looked the official words up from itself, when the song held none; its
/// id lets a later correction of that entry replace the words.
/// </param>
/// <param name="LineTiming">
/// The song's official synced LRC with each line the transcript heard timed from the audio
/// (<see cref="LyricsLineTimer"/>); null when the song had no synced LRC or nothing was heard.
/// </param>
public record TranscriptionResult(
    string? SyncedLyrics, string? PlainLyrics, string Model, bool AlignedToReference = false, int? ReferenceLrclibId = null,
    LyricsLineTiming? LineTiming = null);

public sealed class TranscriptionUnavailableException(string message) : InvalidOperationException(message);

/// <summary>
/// The provider is rate-limiting us, or a local slot never came free. Deliberately its own type: this means
/// <b>we never got an answer</b>, which is categorically different from a transcription that came back and
/// told us nothing. Background callers must retry later rather than recording a verdict, because writing
/// "inconclusive" here would burn a song's probe attempts on our own throttling.
/// </summary>
/// <param name="retryAfter">How long until asking again could succeed, when anyone knows.</param>
public sealed class TranscriptionRateLimitedException(string message, TimeSpan? retryAfter = null) : Exception(message)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>What a speech-to-text model heard.</summary>
/// <param name="Words">Every word it timed, blank ones included: their times still mark where a line ends.</param>
/// <param name="Segments">Whisper's coarse segments, for when it timed no words; empty from other models.</param>
public sealed record Transcript(
    string Model, string? Text, IReadOnlyList<TimedWord> Words, IReadOnlyList<TranscriptSegment> Segments);

public interface ILyricsTranscriptionService
{
    /// <summary>True when a key + base URL are configured (the transcribe endpoint 503s otherwise).</summary>
    bool IsConfigured { get; }

    /// <summary>True when credentials are present AND the <c>lyrics:ai-transcription</c> module is enabled at runtime.</summary>
    Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(IsConfigured);

    /// <summary>
    /// Transcodes the file to a compact mono mp3 with ffmpeg, POSTs it to the configured
    /// OpenAI-compatible <c>/audio/transcriptions</c> endpoint for word-level timing, then builds the
    /// synced LRC — preferring LLM alignment of the song's official lyrics (LRCLIB plain) to Whisper's
    /// word clock, falling back to a deterministic split. Throws on a transcode or API failure.
    /// </summary>
    /// <param name="beforeRetry">
    /// Runs before each retry of an upload that failed (not one the provider refused with a 429, which it
    /// did not count); the audio meter's <see cref="TranscriptionAudioBudget.SpendAsync{T}"/> hands one over
    /// to count the audio sent again.
    /// </param>
    Task<TranscriptionResult> TranscribeAsync(
        SongMetadata song, string audioFilePath, CancellationToken ct = default, Func<CancellationToken, Task>? beforeRetry = null);

    /// <summary>
    /// Transcribes a single short WINDOW of a file and returns its words on the track's own clock (times are
    /// shifted back by <paramref name="startSeconds"/>, so callers compare them directly against an LRC).
    ///
    /// This is the cheap half of the API: the free-tier audio budget is measured in audio-seconds, so a 30s
    /// window costs about a seventh of what a whole song does. That is what makes checking every song's
    /// timing affordable — the check only needs to see enough of the track to tell whether the LRC's claims
    /// land where the words actually are.
    /// </summary>
    /// <param name="lyrics">
    /// The song's lyrics, when it has any. Their opening words are seeded into Whisper's <c>prompt</c>: Whisper
    /// conditions on it, so feeding it the words we expect markedly raises how many it gets right — which is
    /// exactly what the alignment then scores on. Free: the prompt is not audio and does not touch the
    /// audio-seconds budget. Their language is sent too, when it is clear and not English
    /// (<see cref="LyricsLanguage"/>).
    /// </param>
    Task<IReadOnlyList<TimedWord>> TranscribeClipAsync(
        string audioFilePath,
        double startSeconds,
        double lengthSeconds,
        string? lyrics = null,
        CancellationToken ct = default,
        Func<CancellationToken, Task>? beforeRetry = null);
}

/// <summary>
/// Talks to an OpenAI-compatible audio-transcriptions endpoint (OpenAI Whisper, Groq, a self-hosted
/// whisper) and turns the verbose_json segments into an LRC. Options are read per-call via
/// <see cref="IOptionsMonitor{T}"/> so the model/key can change at runtime without a restart.
/// </summary>
public sealed class LyricsTranscriptionService(
    HttpClient httpClient,
    ILrcLibService lrcLib,
    LlmLyricsAligner aligner,
    LyricsTranscriptionRateLimiter rateLimiter,
    IOptionsMonitor<LyricsTranscriptionOptions> options,
    IOptions<MusicEnricherOptions> enricherOptions,
    ILogger<LyricsTranscriptionService> logger,
    IProviderRegistry? providerRegistry = null,
    GeminiTranscriptionClient? gemini = null) : ILyricsTranscriptionService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public bool IsConfigured => options.CurrentValue.IsConfigured;

    public async Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        var opts = options.CurrentValue;
        if (!opts.HasCredentials)
            return false;
        return providerRegistry is null
            ? opts.Enabled
            : await providerRegistry.IsEnabledAsync(ProviderModuleIds.LyricsAiTranscription, ct).ConfigureAwait(false);
    }

    public async Task<TranscriptionResult> TranscribeAsync(
        SongMetadata song, string audioFilePath, CancellationToken ct = default, Func<CancellationToken, Task>? beforeRetry = null)
    {
        var opts = options.CurrentValue;
        if (!await IsAvailableAsync(ct).ConfigureAwait(false))
            throw new TranscriptionUnavailableException("Lyrics transcription is disabled or not configured (missing BaseUrl/ApiKey).");

        if (!File.Exists(audioFilePath))
            throw new FileNotFoundException("Audio file not found on disk.", audioFilePath);

        var tempMp3 = Path.Combine(Path.GetTempPath(), $"mh-stt-{Guid.NewGuid():N}.mp3");
        try
        {
            await TranscodeToMp3Async(audioFilePath, tempMp3, ct);

            // Official lyric text (correct line breaks + punctuation) yields the best lines; prefer LRCLIB
            // plain. Whisper supplies the timing; the LLM only chooses where lines start.
            //
            // Resolved BEFORE the upload on purpose: it also seeds Whisper's prompt. Transcription is not
            // deterministic, and the forced aligner only trusts a run whose words overlap the reference
            // enough — so an unprimed run can land either side of that bar on the same song, which is why
            // asking twice used to give two different answers. Priming it costs nothing and stops most of
            // that coin-flip at the source.
            var (referenceText, referenceLrclibId) = await ResolveReferenceLyricsAsync(song, ct);

            // The run is on the audio meter either way. Gemini has no share of Whisper's allowance, but counting
            // it there keeps what the background may send to a paid service bounded.
            var heard = referenceText is null && gemini is not null ? await gemini.TryTranscribeAsync(tempMp3, ct) : null;
            heard ??= ToTranscript(await UploadWithRetryAsync(tempMp3, opts, referenceText, beforeRetry, ct), opts.Model);
            var words = WithoutBlanks(heard.Words);
            var transcriptText = heard.Text.TrimToNull();

            var refLines = LrcBuilder.SplitReferenceLines(referenceText);
            List<(double Start, string Text)>? lines = null;
            var alignedToReference = false;

            if (refLines is { Count: > 0 } && words.Count > 0)
            {
                // Tier B — we have the official lyrics. Deterministic forced alignment is robust to
                // repeated lines (an LLM can't tell which repetition is which and collapses the timing);
                // the LLM is only a fallback if the reference text doesn't match the audio well.
                var forced = ForcedLyricsAligner.AlignDetailed(refLines, words);
                lines = forced?.Lines;
                if (LrcBuilder.IsDegenerate(lines))
                    lines = null;

                logger.LogInformation(
                    "Transcription alignment for SongId={SongId}: forced alignment {Outcome} (word agreement {Ratio:P0}, {Words} transcript words vs {Lines} lyric lines).",
                    song.Id,
                    lines is null ? "rejected" : "accepted",
                    forced?.MatchRatio ?? 0,
                    words.Count,
                    refLines.Count);

                if (lines is null && opts.UseLlmAlignment && aligner.IsAvailable)
                {
                    lines = await aligner.AlignReferenceLinesAsync(refLines, words, ct);
                    if (LrcBuilder.IsDegenerate(lines))
                        lines = null;
                }

                // Only a *successful* alignment carries the official words — the fallbacks below emit
                // the transcript's own wording, which is not a re-sync of the curated lyrics.
                alignedToReference = lines is { Count: > 0 };
            }
            else if (opts.UseLlmAlignment && aligner.IsAvailable && words.Count > 0)
            {
                // Tier C — no official lyrics: let the LLM re-segment the raw transcript into clean lines.
                lines = await aligner.ResegmentAsync(words, ct);
                if (LrcBuilder.IsDegenerate(lines))
                    lines = null;
            }

            // Fallback: deterministic pause/word-cap split, then coarse Whisper segments.
            lines ??= LrcBuilder.BuildLinesFromWords(heard.Words, opts.LineSplitPauseSeconds, opts.LineSplitMaxWords)
                      ?? LrcBuilder.BuildLinesFromSegments(heard.Segments);

            // Identical repeated lines (e.g. a "baby baby baby" hook) sometimes collapse onto one
            // timestamp during alignment — spread such runs evenly across their gap.
            if (lines is { Count: > 0 })
                LrcBuilder.SpreadRepeatedConsecutiveLines(lines);

            var synced = lines is { Count: > 0 } ? LrcBuilder.Format(lines) : null;
            var plain = referenceText.TrimToNull() ?? transcriptText;
            var lineTiming = TimeOfficialLines(song, words);
            return new TranscriptionResult(synced, plain, heard.Model, alignedToReference, referenceLrclibId, lineTiming);
        }
        finally
        {
            TryDelete(tempMp3);
        }
    }

    public async Task<IReadOnlyList<TimedWord>> TranscribeClipAsync(
        string audioFilePath,
        double startSeconds,
        double lengthSeconds,
        string? lyrics = null,
        CancellationToken ct = default,
        Func<CancellationToken, Task>? beforeRetry = null)
    {
        var opts = options.CurrentValue;
        if (!await IsAvailableAsync(ct).ConfigureAwait(false))
            throw new TranscriptionUnavailableException("Lyrics transcription is disabled or not configured (missing BaseUrl/ApiKey).");

        if (!File.Exists(audioFilePath))
            throw new FileNotFoundException("Audio file not found on disk.", audioFilePath);

        if (lengthSeconds <= 0)
            return Array.Empty<TimedWord>();

        var start = Math.Max(0, startSeconds);
        var tempMp3 = Path.Combine(Path.GetTempPath(), $"mh-stt-clip-{Guid.NewGuid():N}.mp3");
        try
        {
            await TranscodeToMp3Async(audioFilePath, tempMp3, ct, start, lengthSeconds);
            var response = await UploadWithRetryAsync(tempMp3, opts, lyrics, beforeRetry, ct);

            // The clip's clock starts at zero; put the words back on the track's clock so the caller can
            // compare them with an LRC without having to remember the window it asked for.
            return WithoutBlanks(ToTranscript(response, opts.Model).Words)
                .Select(w => w with { Start = w.Start + start, End = w.End + start })
                .ToList();
        }
        finally
        {
            TryDelete(tempMp3);
        }
    }

    /// <summary>
    /// Times the lines of the song's own synced LRC from the words just heard, for the AI view to show instead of
    /// the interpolated transcription when the LRC's timestamps are off. Null without an LRC or without words.
    /// </summary>
    private LyricsLineTiming? TimeOfficialLines(SongMetadata song, List<TimedWord> words)
    {
        var lrc = LyricsTimingValidator.ParseLrc(song.SyncedLyrics);
        if (lrc.Count == 0 || words.Count == 0)
            return null;
        double? duration = song.DurationMs is { } ms ? ms / 1000d : song.DurationSeconds;
        var timing = LyricsLineTimer.Time(lrc, words, duration);
        logger.LogInformation(
            "Line timing for SongId={SongId}: {Verdict}, {Timed} of {Lines} lines heard.",
            song.Id, timing.Verdict, timing.TimedCount, lrc.Count);
        return timing;
    }

    private static Transcript ToTranscript(WhisperVerboseResponse response, string model) => new(
        model,
        response.Text,
        (response.Words ?? []).Select(w => new TimedWord(w.Word ?? string.Empty, w.Start, w.End)).ToList(),
        (response.Segments ?? []).Select(s => new TranscriptSegment(s.Start, s.Text)).ToList());

    /// <summary>The words alignment can match: no blanks, no surrounding space.</summary>
    private static List<TimedWord> WithoutBlanks(IReadOnlyList<TimedWord> words)
        => words.Where(w => !string.IsNullOrWhiteSpace(w.Word))
            .Select(w => w with { Word = w.Word.Trim() })
            .ToList();

    /// <summary>
    /// Official lyric text for the song: the stored LRCLIB plain lyrics, else a fresh LRCLIB fetch, with the
    /// entry it came from in the second case.
    /// </summary>
    private async Task<(string? Text, int? FetchedLrclibId)> ResolveReferenceLyricsAsync(SongMetadata song, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(song.PlainLyrics))
            return (song.PlainLyrics, null);
        if (providerRegistry is not null
            && !await providerRegistry.IsEnabledAsync(ProviderModuleIds.LyricsLrcLib, ct).ConfigureAwait(false))
            return (null, null);
        try
        {
            var result = await lrcLib.FetchLyricsAsync(song, ct);
            var text = result?.PlainLyrics.TrimToNull();
            return (text, text is null ? null : result?.LrclibId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "LRCLIB reference-lyrics fetch failed for SongId={SongId}; transcribing without it.", song.Id);
            return (null, null);
        }
    }

    /// <summary>
    /// Down-mixes to mono 16 kHz mp3 via ffmpeg — Whisper resamples to 16 kHz mono internally anyway,
    /// so this is lossless to accuracy while keeping a full song well under OpenAI's 25 MB upload cap.
    /// Mirrors the concurrent-stream-read pattern used by <c>FpcalcService</c> to avoid pipe deadlock.
    /// </summary>
    private async Task TranscodeToMp3Async(
        string inputPath, string outputPath, CancellationToken ct, double? startSeconds = null, double? lengthSeconds = null)
    {
        var ffmpeg = string.IsNullOrWhiteSpace(enricherOptions.Value.FfmpegPath)
            ? "ffmpeg"
            : enricherOptions.Value.FfmpegPath;

        var psi = new ProcessStartInfo(ffmpeg)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-y");
        // -ss BEFORE -i is the fast input seek: ffmpeg jumps to the keyframe instead of decoding the whole
        // file up to the window, which is the difference between a clip probe costing milliseconds and
        // costing as much as a full transcode.
        if (startSeconds is > 0)
        {
            psi.ArgumentList.Add("-ss");
            psi.ArgumentList.Add(startSeconds.Value.ToString("0.###", CultureInfo.InvariantCulture));
        }
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(inputPath);
        if (lengthSeconds is > 0)
        {
            psi.ArgumentList.Add("-t");
            psi.ArgumentList.Add(lengthSeconds.Value.ToString("0.###", CultureInfo.InvariantCulture));
        }
        // ffmpeg carries tags and cover art over by default. The model needs neither, and they name the song.
        psi.ArgumentList.Add("-vn");
        psi.ArgumentList.Add("-map_metadata");
        psi.ArgumentList.Add("-1");
        psi.ArgumentList.Add("-ac");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-ar");
        psi.ArgumentList.Add("16000");
        psi.ArgumentList.Add("-b:a");
        psi.ArgumentList.Add("96k");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("mp3");
        psi.ArgumentList.Add(outputPath);

        try
        {
            using var process = new Process { StartInfo = psi };
            process.Start();

            var outputTask = process.StandardOutput.ReadToEndAsync(ct);
            var errorTask = process.StandardError.ReadToEndAsync(ct);
            await process.WaitOrKillAsync(Task.WhenAll(outputTask, errorTask, process.WaitForExitAsync(ct)));

            if (process.ExitCode != 0)
            {
                var stderr = errorTask.Result.Trim();
                throw new InvalidOperationException(
                    $"ffmpeg transcode failed (exit {process.ExitCode}): {Truncate(stderr, 400)}");
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception)
        {
            throw new InvalidOperationException(
                $"ffmpeg not found ('{ffmpeg}'). Put it on PATH or set MusicEnricher:FfmpegPath.", ex);
        }
    }

    /// <summary>
    /// The leading words of the reference lyrics, for Whisper's <c>prompt</c>. Capped well inside Whisper's
    /// 224-token prompt window — anything past that is silently dropped by the API anyway.
    /// </summary>
    private static string? BuildPrompt(string? referenceText)
    {
        if (string.IsNullOrWhiteSpace(referenceText))
            return null;
        var words = referenceText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', words.Take(150));
    }

    /// <summary>The longest <c>prompt</c> the transcription API accepts; a longer one is refused with 400 invalid_prompt.</summary>
    internal const int MaxPromptChars = 896;

    /// <summary>
    /// Cuts a prompt to <see cref="MaxPromptChars"/> at a word boundary. Applied where the prompt is sent, so
    /// every caller's prompt fits: 150 words of real lyrics often run past the limit, and the API rejects the
    /// whole request rather than truncating. <see cref="string.Length"/> counts UTF-16 units, never fewer than
    /// the API's characters, so the cap holds for any script.
    /// </summary>
    internal static string? CapPrompt(string? prompt)
    {
        if (prompt is null || prompt.Length <= MaxPromptChars)
            return prompt;
        var cut = prompt.LastIndexOf(' ', MaxPromptChars);
        if (cut <= 0)
            cut = char.IsHighSurrogate(prompt[MaxPromptChars - 1]) ? MaxPromptChars - 1 : MaxPromptChars; // never split a surrogate pair
        return prompt[..cut].TrimEnd();
    }

    /// <summary>Posts the mp3 to <c>/audio/transcriptions</c>, retrying transient failures with backoff.</summary>
    private async Task<WhisperVerboseResponse> UploadWithRetryAsync(
        string mp3Path,
        LyricsTranscriptionOptions opts,
        string? lyrics,
        Func<CancellationToken, Task>? beforeRetry,
        CancellationToken ct)
    {
        var url = $"{opts.BaseUrl.TrimEnd('/')}/audio/transcriptions";
        var promptText = CapPrompt(BuildPrompt(lyrics));
        // Whisper wrongly hearing English is what costs a song its words. English lyrics it took for another
        // language still came out in English, and forcing the language made them no better.
        var language = LyricsLanguage.Detect(lyrics) is var detected and not "en" ? detected : null;
        var maxAttempts = Math.Max(0, opts.MaxRetries) + 1;

        // Whether the last attempt sent audio the provider may have counted: a 429 is a refusal, not a run.
        var lastAttemptCounted = false;
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            // Per ATTEMPT, not per call: the provider counts a retry as another request, so metering the
            // call would let one reservation fire three times and trip the very limit we are avoiding.
            if (!await rateLimiter.TryAcquireAsync(TimeSpan.FromSeconds(opts.RateLimitMaxWaitSeconds), ct))
            {
                var wait = rateLimiter.RetryRemaining;
                throw new TranscriptionRateLimitedException(
                    $"No transcription rate-limit slot came free within {opts.RateLimitMaxWaitSeconds}s.",
                    wait > TimeSpan.Zero ? wait : null);
            }
            // After the limiter, so a retry it never let through is not charged.
            if (lastAttemptCounted && beforeRetry is not null)
                await beforeRetry(ct);
            lastAttemptCounted = true;

            // A fresh stream + form per attempt — request content can't be replayed once consumed.
            using var form = new MultipartFormDataContent();
            await using var fileStream = File.OpenRead(mp3Path);
            var fileContent = new StreamContent(fileStream);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/mpeg");
            form.Add(fileContent, "file", Path.GetFileName(mp3Path));
            form.Add(new StringContent(opts.Model), "model");
            form.Add(new StringContent("verbose_json"), "response_format");
            form.Add(new StringContent("segment"), "timestamp_granularities[]");
            form.Add(new StringContent("word"), "timestamp_granularities[]");
            if (!string.IsNullOrWhiteSpace(promptText))
                form.Add(new StringContent(promptText), "prompt");
            if (language is not null)
                form.Add(new StringContent(language), "language");

            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = form };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", opts.ApiKey);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(opts.TimeoutSeconds));

            try
            {
                using var resp = await httpClient.SendAsync(req, cts.Token);
                if (resp.IsSuccessStatusCode)
                {
                    var parsed = await resp.Content.ReadFromJsonAsync<WhisperVerboseResponse>(Json, cts.Token);
                    return parsed ?? throw new InvalidOperationException("Transcription API returned an empty body.");
                }

                var body = await resp.Content.ReadAsStringAsync(cts.Token);
                // Never log the Authorization header; the URL/body here carry no secret.
                logger.LogWarning("Transcription failed: {Status} {Body}", (int)resp.StatusCode, Truncate(body, 512));

                var retryAfter = RetryAfterHeader.Read(resp, DateTimeOffset.UtcNow);
                if (resp.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    // The provider knows how long it wants us gone; guessing is how a back-off turns into a
                    // 429 storm. Tell the limiter so every other worker pauses too, not just this one.
                    rateLimiter.NoteBackoff(retryAfter ?? TimeSpan.FromSeconds(5));

                    // A wait longer than any caller will sit through (a spent daily quota) is not worth a
                    // retry: it is refused locally anyway, and only this response knows the real wait.
                    if (retryAfter > TimeSpan.FromSeconds(opts.RateLimitMaxWaitSeconds))
                    {
                        throw new TranscriptionRateLimitedException(
                            $"Transcription API is rate-limiting us: {Truncate(body, 300)}", retryAfter);
                    }
                }

                if (attempt < maxAttempts - 1 && RetryingJsonPost.IsRetryableStatus(resp.StatusCode))
                {
                    lastAttemptCounted = resp.StatusCode != HttpStatusCode.TooManyRequests;
                    await Task.Delay(ComputeBackoff(attempt), ct);
                    continue;
                }

                if (resp.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    throw new TranscriptionRateLimitedException(
                        $"Transcription API is rate-limiting us: {Truncate(body, 300)}", retryAfter);
                }

                // Not about this song: a wrong key or a provider that is down fails every song alike.
                if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.PaymentRequired or HttpStatusCode.Forbidden
                    || (int)resp.StatusCode >= 500)
                {
                    throw new TranscriptionRateLimitedException(
                        $"Transcription API returned {(int)resp.StatusCode}: {Truncate(body, 300)}", TimeSpan.FromHours(1));
                }
                throw new HttpRequestException(
                    $"Transcription API returned {(int)resp.StatusCode}: {Truncate(body, 300)}", null, resp.StatusCode);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // caller cancellation — never retry
            }
            // An HttpRequestException carrying a status is the verdict thrown above for a response we chose not
            // to retry (a 400 invalid_prompt, say); only a status-less one is a network failure worth another try.
            catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException { StatusCode: null } or IOException)
            {
                if (attempt >= maxAttempts - 1)
                {
                    if (ex is OperationCanceledException)
                        throw new TimeoutException(
                            $"Transcription timed out after {opts.TimeoutSeconds}s ({maxAttempts} attempt(s)).", ex);
                    throw;
                }

                logger.LogWarning(ex,
                    "Transient error calling transcription API (attempt {Attempt}/{Max}); retrying.",
                    attempt + 1, maxAttempts);
                await Task.Delay(ComputeBackoff(attempt), ct);
            }
        }
    }

    /// <summary>
    /// Exponential backoff with jitter — and a floor. Full jitter (<c>rand * base</c>) can return almost
    /// zero, which meant a rate-limited retry could go back out within milliseconds and be rejected again;
    /// half the interval is fixed so a retry is always meaningfully later than the attempt it follows.
    /// </summary>
    internal static TimeSpan ComputeBackoff(int attempt)
    {
        var baseMs = Math.Min(750.0 * Math.Pow(2, attempt), 8000);
        var jittered = (baseMs / 2) + (Random.Shared.NextDouble() * (baseMs / 2));
        return TimeSpan.FromMilliseconds(jittered);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* best-effort temp cleanup */ }
    }

    internal static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    // --- verbose_json DTOs (OpenAI Whisper) ---

    public sealed class WhisperVerboseResponse
    {
        [JsonPropertyName("text")]
        public string? Text { get; set; }

        [JsonPropertyName("language")]
        public string? Language { get; set; }

        [JsonPropertyName("duration")]
        public double? Duration { get; set; }

        [JsonPropertyName("segments")]
        public List<WhisperSegment>? Segments { get; set; }

        [JsonPropertyName("words")]
        public List<WhisperWord>? Words { get; set; }
    }

    public sealed class WhisperSegment
    {
        [JsonPropertyName("start")]
        public double Start { get; set; }

        [JsonPropertyName("end")]
        public double End { get; set; }

        [JsonPropertyName("text")]
        public string? Text { get; set; }
    }

    public sealed class WhisperWord
    {
        [JsonPropertyName("word")]
        public string? Word { get; set; }

        [JsonPropertyName("start")]
        public double Start { get; set; }

        [JsonPropertyName("end")]
        public double End { get; set; }
    }
}
