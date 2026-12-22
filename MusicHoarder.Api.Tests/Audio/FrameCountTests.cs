using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Tests.Audio;

/// <summary>
/// Reading a song's length runs ffprobe on what may be slow network storage, so requests share the probes
/// and only so many run at once. ffprobe is a script that records its runs and waits to be let go.
/// </summary>
public sealed class FrameCountTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("mh-frame-count-");

    public void Dispose() => root.Delete(recursive: true);

    private string At(string name) => Path.Combine(root.FullName, name);

    private int Runs => File.Exists(At("runs")) ? File.ReadAllLines(At("runs")).Length : 0;

    private void LetGo() => File.WriteAllText(At("go"), "");

    private FfmpegPcmDecoder Decoder()
    {
        File.WriteAllText(At("ffprobe"),
            $$"""
            #!/bin/sh
            echo run >> '{{At("runs")}}'
            while [ ! -e '{{At("go")}}' ]; do sleep 0.02; done
            echo '{"streams":[{"duration":"2.0"}]}'
            """);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(At("ffprobe"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return new FfmpegPcmDecoder(
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions { FfmpegPath = At("ffmpeg") }),
            NullLogger<FfmpegPcmDecoder>.Instance);
    }

    private string Song(int i)
    {
        var path = At($"{i}.opus");
        File.WriteAllBytes(path, [1, 2, 3]);
        return path;
    }

    private async Task UntilRuns(int count)
    {
        for (var i = 0; i < 500 && Runs < count; i++)
            await Task.Delay(10);
        await Task.Delay(100); // and no more than that
        Assert.Equal(count, Runs);
    }

    [Fact]
    public async Task Simultaneous_requests_for_one_song_share_one_probe_even_when_the_first_to_ask_leaves()
    {
        if (OperatingSystem.IsWindows())
            return;
        var decoder = Decoder();
        var song = Song(1);
        using var leave = new CancellationTokenSource();

        var first = decoder.CountFramesAsync(song, DecodePool.Library, leave.Token);
        var others = Enumerable.Range(0, 20).Select(_ => decoder.CountFramesAsync(song, DecodePool.Library, default)).ToList();
        await UntilRuns(1);
        leave.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        LetGo();

        Assert.All(await Task.WhenAll(others), frames => Assert.Equal(2 * WavStreamResult.SampleRate, frames));
        Assert.Equal(1, Runs);
    }

    [Fact]
    public async Task Only_so_many_probes_run_at_once_and_one_nobody_waits_for_any_more_never_does()
    {
        if (OperatingSystem.IsWindows())
            return;
        var decoder = Decoder();
        using var leave = new CancellationTokenSource();

        // Share links have two of their own, so a flood of them leaves the library's alone.
        var shared = Enumerable.Range(0, 6).Select(i => decoder.CountFramesAsync(Song(i), DecodePool.Share, default)).ToList();
        await UntilRuns(2);
        var running = Enumerable.Range(10, 8).Select(i => decoder.CountFramesAsync(Song(i), DecodePool.Library, default)).ToList();
        await UntilRuns(10);
        var left = Enumerable.Range(20, 12).Select(i => decoder.CountFramesAsync(Song(i), DecodePool.Library, leave.Token)).ToList();
        await Task.Delay(100);
        Assert.Equal(10, Runs);

        leave.Cancel();
        foreach (var task in left)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        LetGo();
        await Task.WhenAll(running.Concat(shared));

        Assert.Equal(6 + 8, Runs);
    }

    [Fact]
    public async Task A_probe_too_slow_for_the_request_has_its_answer_ready_for_the_retry()
    {
        if (OperatingSystem.IsWindows())
            return;
        var decoder = Decoder();
        var song = Song(1);

        await Assert.ThrowsAsync<TimeoutException>(() => decoder.CountFramesAsync(song, DecodePool.Library, default));
        LetGo();

        Assert.Equal(2 * WavStreamResult.SampleRate, await decoder.CountFramesAsync(song, DecodePool.Library, default));
        Assert.Equal(1, Runs);
    }
}
