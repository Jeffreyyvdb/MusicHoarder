using CsCheck;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Quality;

namespace MusicHoarder.Api.Tests.Quality;

public class QualityDossierFactoryPropertyTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly Gen<QualityGradingOptions> Limits = Gen.Select(
        Gen.Int[3_000, 20_000], Gen.Int[0, 200], Gen.Int[16, 512],
        (maxChars, maxEntries, maxValue) => new QualityGradingOptions
        {
            MaxDossierChars = maxChars,
            MaxChangeLogEntries = maxEntries,
            MaxChangeValueChars = maxValue,
        });

    private static readonly Gen<string?> Value = Gen.String[Gen.Char[' ', '~'], 0, 600].Null(0.2);

    private static readonly Gen<(string? Old, string? New)[]> ChangeLog = Gen.Select(Value, Value).Array[0, 300];

    [Fact]
    [Trait("Regression", "#417")]
    public void A_dossier_never_outgrows_its_limit_however_long_the_change_log()
    {
        Gen.Select(Limits, ChangeLog).Sample((limits, log) =>
        {
            var factory = new QualityDossierFactory(new FixedResolver(), new FixedOptions(limits));
            var song = Song();
            if (QualityGradingPrompt.SerializeDossier(factory.Build(song, [])).Length > limits.MaxDossierChars)
                return;

            var changes = log.Select((c, i) => new SongMetadataChange
            {
                SongId = song.Id,
                FieldName = "Title",
                OldValue = c.Old,
                NewValue = c.New,
                Source = "enrichment",
                Confidence = 0.9,
                CreatedAtUtc = Start.AddMinutes(i),
                AppliedAtUtc = Start.AddMinutes(i),
            }).ToList();

            var dossier = factory.Build(song, changes);

            Assert.True(QualityGradingPrompt.SerializeDossier(dossier).Length <= limits.MaxDossierChars);
            Assert.True(dossier.ChangeLog.Count <= limits.MaxChangeLogEntries);
        });
    }

    private static SongMetadata Song() => new()
    {
        Id = 7,
        OwnerUserId = Api.Auth.WellKnownUsers.OwnerId,
        SourcePath = "/root/music/Artist/Album/01 - Song.mp3",
        FileName = "01 - Song.mp3",
        Extension = ".mp3",
        FileSizeBytes = 5_800_000,
        LastModifiedUtc = Start,
        IndexedAtUtc = Start,
        Title = "Song",
        Artist = "Artist",
    };

    private sealed class FixedResolver : IDestinationPathResolver
    {
        public string ResolvePath(SongMetadata song) => "/dest/Artist/Album/01 - Song.mp3";
    }

    private sealed class FixedOptions(QualityGradingOptions value) : IOptionsMonitor<QualityGradingOptions>
    {
        public QualityGradingOptions CurrentValue => value;
        public QualityGradingOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<QualityGradingOptions, string?> listener) => null;
    }
}
