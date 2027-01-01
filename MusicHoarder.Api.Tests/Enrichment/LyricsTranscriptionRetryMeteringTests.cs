using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Audio;

namespace MusicHoarder.Api.Tests.Enrichment;

/// <summary>
/// A retry of a transcription upload sends the audio again, and the provider's quota counts it again, so the
/// audio meter must count it too. Runs the real transcoder and retry loop against a provider that fails once.
/// </summary>
public sealed class LyricsTranscriptionRetryMeteringTests : IDisposable
{
    private readonly DirectoryInfo _tmpDir = Directory.CreateTempSubdirectory("mh-stt-retry-");

    public void Dispose() => _tmpDir.Delete(recursive: true);

    [FfmpegFact]
    public async Task a_retried_upload_is_metered_once_per_upload()
    {
        var audio = LyricsTranscriptionPromptTests.MakeSilence(_tmpDir);

        var provider = new FailsOnceProvider();
        var (transcriber, db, budget) = Wire(provider);
        await using var _ = db;

        await budget.SpendAsync(
            TranscriptionPurpose.TimingProbe,
            2,
            retry => transcriber.TranscribeClipAsync(audio, 0, 2, null, CancellationToken.None, retry),
            CancellationToken.None);

        Assert.Equal(2, provider.Uploads);
        Assert.Equal(2, await db.TranscriptionAudioSpends.CountAsync());
    }

    [FfmpegFact]
    public async Task a_retry_after_a_429_is_not_metered_again_since_the_provider_counted_nothing()
    {
        var audio = LyricsTranscriptionPromptTests.MakeSilence(_tmpDir);

        var provider = new FailsOnceProvider(HttpStatusCode.TooManyRequests);
        var (transcriber, db, budget) = Wire(provider);
        await using var _ = db;

        await budget.SpendAsync(
            TranscriptionPurpose.TimingProbe,
            2,
            retry => transcriber.TranscribeClipAsync(audio, 0, 2, null, CancellationToken.None, retry),
            CancellationToken.None);

        Assert.Equal(2, provider.Uploads);
        Assert.Equal(1, await db.TranscriptionAudioSpends.CountAsync());
    }

    private static (LyricsTranscriptionService, MusicHoarderDbContext, TranscriptionAudioBudget) Wire(HttpMessageHandler provider)
    {
        var db = new MusicHoarderDbContext(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
        return (LyricsTranscriptionPromptTests.Wire(provider), db, TestBudget.Over(db, new LyricsTimingOptions()));
    }

    private sealed class FailsOnceProvider(HttpStatusCode first = HttpStatusCode.InternalServerError) : HttpMessageHandler
    {
        public int Uploads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Uploads++;
            if (Uploads == 1)
            {
                var refusal = new HttpResponseMessage(first) { Content = new StringContent("boom") };
                refusal.Headers.TryAddWithoutValidation("Retry-After", "1");
                return Task.FromResult(refusal);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"text\":\"\",\"words\":[],\"segments\":[]}", Encoding.UTF8, "application/json"),
            });
        }
    }
}
