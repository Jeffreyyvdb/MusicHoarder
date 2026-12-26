using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Tests.Audio;

namespace MusicHoarder.Api.Tests.Enrichment;

/// <summary>
/// Gemini stands in for Whisper on songs without official lyrics, and only there. Whatever goes wrong with it,
/// the song ends up with what Whisper alone would have given.
/// </summary>
public sealed class GeminiTranscriptionTests : IDisposable
{
    private const string Title = "Tagged title";

    private const string GeminiAnswer = """
        {"status":"completed","steps":[
          {"type":"thought"},
          {"type":"model_output","content":[{"type":"text","text":"Slow, down and wait for me by the old river tonight my love","annotations":[
            {"type":"word_info","text":"Slow,","start_offset":"16.500s","end_offset":"17.4s"},
            {"type":"word_info","text":"down","start_offset":"18s","end_offset":"18.4s"},
            {"type":"word_info","text":"and","start_offset":"19s","end_offset":"19.4s"},
            {"type":"word_info","text":"wait","start_offset":"20s","end_offset":"20.4s"},
            {"type":"word_info","text":"for","start_offset":"21s","end_offset":"21.4s"},
            {"type":"word_info","text":"me","start_offset":"22s","end_offset":"22.4s"},
            {"type":"word_info","text":"by","start_offset":"23s","end_offset":"23.4s"},
            {"type":"word_info","text":"the","start_offset":"24s","end_offset":"24.4s"},
            {"type":"word_info","text":"old","start_offset":"25s","end_offset":"25.4s"},
            {"type":"word_info","text":"river","start_offset":"26s","end_offset":"26.4s"},
            {"type":"word_info","text":"tonight","start_offset":"27s","end_offset":"27.4s"},
            {"type":"word_info","text":"my","start_offset":"28s","end_offset":"28.4s"},
            {"type":"word_info","text":"love","start_offset":"29s","end_offset":"29.4s"}]}]}]}
        """;

    private const string GeminiHeardNothing =
        """{"status":"completed","steps":[{"type":"model_output","content":[{"type":"text","text":""}]}]}""";

    private const string GeminiHeardAnInstrumental = """
        {"status":"completed","steps":[{"type":"model_output","content":[{"type":"text","text":"¡Ah!","annotations":[
          {"type":"word_info","text":"¡Ah!","start_offset":"19.26s","end_offset":"19.6s"}]}]}]}
        """;

    private readonly DirectoryInfo _tmpDir = Directory.CreateTempSubdirectory("mh-gemini-");

    public void Dispose() => _tmpDir.Delete(recursive: true);

    [FfmpegFact]
    public async Task a_song_without_official_lyrics_is_written_out_by_gemini()
    {
        var api = new FakeApis(HttpStatusCode.OK, GeminiAnswer);

        var result = await Wire(api).TranscribeAsync(Song(), MakeSilence());

        Assert.Equal("gemini-transcribe-1", result.Model);
        Assert.Equal("Slow, down and wait for me by the old river tonight my love", result.PlainLyrics);
        Assert.StartsWith("[00:16.50]Slow,", result.SyncedLyrics);
        Assert.Equal((1, 0), (api.GeminiCalls, api.WhisperCalls));
    }

    [FfmpegFact]
    public async Task google_gets_the_sound_without_its_tags_and_is_asked_not_to_keep_it()
    {
        var api = new FakeApis(HttpStatusCode.OK, GeminiAnswer);

        await Wire(api).TranscribeAsync(Song(), MakeSilence());

        using var body = JsonDocument.Parse(api.GeminiBody!);
        Assert.False(body.RootElement.GetProperty("store").GetBoolean());
        var audio = Convert.FromBase64String(body.RootElement.GetProperty("input")[0].GetProperty("data").GetString()!);
        Assert.DoesNotContain(Title, Encoding.Latin1.GetString(audio).Replace("\0", ""));
        Assert.Equal("gemini-key", api.GeminiKey);
        Assert.Empty(api.GeminiUri!.Query);
    }

    [FfmpegFact]
    public async Task a_song_with_official_lyrics_stays_with_whisper()
    {
        var api = new FakeApis(HttpStatusCode.OK, GeminiAnswer);

        var result = await Wire(api).TranscribeAsync(Song(plainLyrics: "Whisper heard this"), MakeSilence());

        Assert.Equal("whisper-test", result.Model);
        Assert.Equal((0, 1), (api.GeminiCalls, api.WhisperCalls));
    }

    [FfmpegTheory]
    [InlineData("", true)]
    [InlineData("gemini-key", false)]
    public async Task without_a_key_or_switched_off_nothing_is_sent_to_google(string key, bool enabled)
    {
        var api = new FakeApis(HttpStatusCode.OK, GeminiAnswer);

        var result = await Wire(api, key, enabled).TranscribeAsync(Song(), MakeSilence());

        Assert.Equal("whisper-test", result.Model);
        Assert.Equal((0, 1), (api.GeminiCalls, api.WhisperCalls));
    }

    [FfmpegTheory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "{}", 2)]
    [InlineData(HttpStatusCode.Forbidden, "{}", 1)]
    [InlineData(HttpStatusCode.OK, GeminiHeardNothing, 1)]
    [InlineData(HttpStatusCode.OK, GeminiHeardAnInstrumental, 1)]
    [InlineData(HttpStatusCode.OK, """{"status":"failed"}""", 1)]
    [InlineData(HttpStatusCode.OK, "not json", 1)]
    public async Task whisper_takes_over_when_gemini_gives_no_song(HttpStatusCode status, string answer, int geminiCalls)
    {
        var api = new FakeApis(status, answer);

        var result = await Wire(api).TranscribeAsync(Song(), MakeSilence());

        Assert.Equal("whisper-test", result.Model);
        Assert.Equal("Whisper heard this", result.PlainLyrics);
        Assert.Equal((geminiCalls, 1), (api.GeminiCalls, api.WhisperCalls));
    }

    private static LyricsTranscriptionService Wire(FakeApis api, string geminiKey = "gemini-key", bool geminiEnabled = true)
    {
        var options = new MutableOptionsMonitor<LyricsTranscriptionOptions>(new LyricsTranscriptionOptions
        {
            BaseUrl = "http://stt.test/v1",
            ApiKey = "whisper-key",
            Model = "whisper-test",
            GeminiApiKey = geminiKey,
            MaxRetries = 1,
            RequestsPerMinute = 100,
        });
        var modules = new Modules(geminiEnabled
            ? [ProviderModuleIds.LyricsAiTranscription, ProviderModuleIds.LyricsGeminiTranscription]
            : [ProviderModuleIds.LyricsAiTranscription]);
        return new LyricsTranscriptionService(
            new HttpClient(api),
            null!,
            new LlmLyricsAligner(
                new HttpClient(api),
                new MutableOptionsMonitor<QualityGradingOptions>(new QualityGradingOptions()),
                options,
                NullLogger<LlmLyricsAligner>.Instance),
            new LyricsTranscriptionRateLimiter(options, NullLogger<LyricsTranscriptionRateLimiter>.Instance),
            options,
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions { SourceDirectory = "/src", DestinationDirectory = "/dst" }),
            NullLogger<LyricsTranscriptionService>.Instance,
            modules,
            new GeminiTranscriptionClient(new HttpClient(api), options, modules, NullLogger<GeminiTranscriptionClient>.Instance));
    }

    private static SongMetadata Song(string? plainLyrics = null) => new()
    {
        SourcePath = "/src/song.wav",
        FileName = "song.wav",
        Extension = ".wav",
        FileSizeBytes = 1,
        LastModifiedUtc = DateTime.UnixEpoch,
        IndexedAtUtc = DateTime.UnixEpoch,
        PlainLyrics = plainLyrics,
    };

    private string MakeSilence()
    {
        var path = Path.Combine(_tmpDir.FullName, "song.wav");
        var psi = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in new[] { "-v", "error", "-y", "-f", "lavfi", "-i", "anullsrc=r=16000:cl=mono", "-t", "2", "-metadata", $"title={Title}", path })
            psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return path;
    }

    private sealed class FakeApis(HttpStatusCode geminiStatus, string geminiAnswer) : HttpMessageHandler
    {
        public int GeminiCalls { get; private set; }
        public int WhisperCalls { get; private set; }
        public string? GeminiBody { get; private set; }
        public string? GeminiKey { get; private set; }
        public Uri? GeminiUri { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Host == "stt.test")
            {
                WhisperCalls++;
                return Answer(HttpStatusCode.OK, """
                    {"text":"Whisper heard this","words":[
                      {"word":"Whisper","start":1.0,"end":1.4},
                      {"word":"heard","start":1.5,"end":1.8},
                      {"word":"this","start":1.9,"end":2.0}],"segments":[]}
                    """);
            }

            GeminiCalls++;
            GeminiUri = request.RequestUri;
            GeminiKey = request.Headers.GetValues("x-goog-api-key").Single();
            GeminiBody = await request.Content!.ReadAsStringAsync(ct);
            return Answer(geminiStatus, geminiAnswer);
        }

        private static HttpResponseMessage Answer(HttpStatusCode status, string json)
            => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private sealed class Modules(HashSet<string> enabled) : IProviderRegistry
    {
        public event Action<ProviderCategory>? Changed { add { } remove { } }
        public Task<bool> IsEnabledAsync(string moduleId, CancellationToken ct = default) => Task.FromResult(enabled.Contains(moduleId));
        public Task<bool> HasAnyEnabledAsync(ProviderCategory category, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> GetPriorityAsync(string moduleId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ProviderModuleState>> GetAllAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ProviderModuleState>> GetCategoryAsync(ProviderCategory category, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<T>> GetEnabledAsync<T>(ProviderCategory category, IEnumerable<T> candidates, Func<T, string> moduleIdOf, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ProviderModuleState?> SetEnabledAsync(string moduleId, bool? enabled, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ProviderModuleState>> ReorderCategoryAsync(ProviderCategory category, IReadOnlyList<string> orderedModuleIds, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ProviderModuleState>> ResetCategoryAsync(ProviderCategory category, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> WaitForChangeOrDelayAsync(ProviderCategory category, TimeSpan delay, CancellationToken ct = default, Task? observedChange = null) => throw new NotSupportedException();
    }
}
