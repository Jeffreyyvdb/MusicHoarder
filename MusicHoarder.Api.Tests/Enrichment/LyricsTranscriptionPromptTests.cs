using System.Diagnostics;
using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Tests.Audio;

namespace MusicHoarder.Api.Tests.Enrichment;

/// <summary>
/// The transcription API refuses a <c>prompt</c> over 896 characters with a 400, so a long lyric prompt has to
/// be cut before it is sent, and a 400 is a final answer that a retry only repeats.
/// </summary>
public sealed class LyricsTranscriptionPromptTests : IDisposable
{
    private readonly DirectoryInfo _tmpDir = Directory.CreateTempSubdirectory("mh-stt-prompt-");

    public void Dispose() => _tmpDir.Delete(recursive: true);

    [Fact]
    public void a_prompt_within_the_limit_is_sent_unchanged()
    {
        var prompt = string.Join(' ', Enumerable.Repeat("word", 100));
        Assert.Equal(prompt, LyricsTranscriptionService.CapPrompt(prompt));
        Assert.Null(LyricsTranscriptionService.CapPrompt(null));
    }

    [Fact]
    public void a_long_prompt_is_cut_at_a_word_boundary_within_the_limit()
    {
        var prompt = string.Join(' ', Enumerable.Repeat("lyrical", 150)); // 1199 chars

        var capped = LyricsTranscriptionService.CapPrompt(prompt)!;

        Assert.InRange(capped.Length, LyricsTranscriptionService.MaxPromptChars - "lyrical ".Length, LyricsTranscriptionService.MaxPromptChars);
        Assert.All(capped.Split(' '), w => Assert.Equal("lyrical", w));
    }

    [Fact]
    public void a_prompt_without_spaces_is_cut_hard_at_the_limit()
    {
        var capped = LyricsTranscriptionService.CapPrompt(new string('x', 2000))!;
        Assert.Equal(LyricsTranscriptionService.MaxPromptChars, capped.Length);
    }

    [Fact]
    public void a_hard_cut_never_splits_a_surrogate_pair()
    {
        var head = new string('a', LyricsTranscriptionService.MaxPromptChars - 1);

        var capped = LyricsTranscriptionService.CapPrompt(head + "\U0001F600" + "tail")!;

        Assert.Equal(head, capped);
    }

    [FfmpegFact]
    public async Task a_long_prompt_reaches_the_api_within_the_limit()
    {
        var audio = MakeSilence();
        var provider = new RecordingProvider(HttpStatusCode.OK);

        await Wire(provider).TranscribeClipAsync(audio, 0, 2, string.Join(' ', Enumerable.Repeat("lyrical", 150)));

        Assert.NotNull(provider.LastPrompt);
        Assert.True(provider.LastPrompt!.Length <= LyricsTranscriptionService.MaxPromptChars);
    }

    [FfmpegFact]
    public async Task the_language_of_the_lyrics_is_sent_only_when_it_is_clear_and_not_english()
    {
        var audio = MakeSilence();
        var provider = new RecordingProvider(HttpStatusCode.OK);
        const string french = """
            Je marche dans la rue et je pense à toi
            Tu m'as dit que c'est pas pour moi mais je n'en sais rien
            Quand on est tous les deux il ne faut pas que tu t'en ailles
            Et si tu es là, je suis comme avec ma mère
            """;

        const string english = """
            I was walking down the road with you and all of my friends
            We never knew what it was that we had to do
            And now they tell me that this is how the story ends
            But I will be there when you are looking for me too
            """;
        Assert.Equal("en", LyricsLanguage.Detect(english));

        await Wire(provider).TranscribeClipAsync(audio, 0, 2, french);
        Assert.Equal("fr", provider.LastLanguage);

        await Wire(provider).TranscribeClipAsync(audio, 0, 2, "hello");
        Assert.Null(provider.LastLanguage);

        await Wire(provider).TranscribeClipAsync(audio, 0, 2, english);
        Assert.Null(provider.LastLanguage);
    }

    [FfmpegFact]
    public async Task a_400_is_not_retried()
    {
        var audio = MakeSilence();
        var provider = new RecordingProvider(HttpStatusCode.BadRequest);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Wire(provider).TranscribeClipAsync(audio, 0, 2, "hello"));

        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
        Assert.Equal(1, provider.Uploads);
    }

    private static LyricsTranscriptionService Wire(HttpMessageHandler provider)
    {
        var options = new StaticOptionsMonitor<LyricsTranscriptionOptions>(new LyricsTranscriptionOptions
        {
            BaseUrl = "http://stt.test/v1",
            ApiKey = "test-key",
            RequestsPerMinute = 100,
        });
        return new LyricsTranscriptionService(
            new HttpClient(provider),
            null!,
            new LlmLyricsAligner(
                new HttpClient(provider),
                new StaticOptionsMonitor<QualityGradingOptions>(new QualityGradingOptions()),
                options,
                NullLogger<LlmLyricsAligner>.Instance),
            new LyricsTranscriptionRateLimiter(options, NullLogger<LyricsTranscriptionRateLimiter>.Instance),
            options,
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions { SourceDirectory = "/src", DestinationDirectory = "/dst" }),
            NullLogger<LyricsTranscriptionService>.Instance);
    }

    private string MakeSilence()
    {
        var path = Path.Combine(_tmpDir.FullName, "clip.wav");
        var psi = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in new[] { "-v", "error", "-y", "-f", "lavfi", "-i", "anullsrc=r=16000:cl=mono", "-t", "2", path })
            psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return path;
    }

    private sealed class RecordingProvider(HttpStatusCode status) : HttpMessageHandler
    {
        public int Uploads { get; private set; }
        public string? LastPrompt { get; private set; }
        public string? LastLanguage { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Uploads++;
            LastLanguage = null;
            if (request.Content is MultipartFormDataContent form)
            {
                foreach (var part in form)
                {
                    if (part.Headers.ContentDisposition?.Name?.Trim('"') == "prompt")
                        LastPrompt = await part.ReadAsStringAsync(ct);
                    if (part.Headers.ContentDisposition?.Name?.Trim('"') == "language")
                        LastLanguage = await part.ReadAsStringAsync(ct);
                }
            }

            return status == HttpStatusCode.OK
                ? new HttpResponseMessage(status)
                {
                    Content = new StringContent("{\"text\":\"\",\"words\":[],\"segments\":[]}", Encoding.UTF8, "application/json"),
                }
                : new HttpResponseMessage(status) { Content = new StringContent("{\"error\":{\"code\":\"invalid_prompt\"}}") };
        }
    }
}
