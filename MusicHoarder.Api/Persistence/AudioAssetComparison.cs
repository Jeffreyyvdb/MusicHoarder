namespace MusicHoarder.Api.Persistence;

/// <summary>
/// How well two stored files agree, start to end (<see cref="Audio.WholeTrackMatch"/>). Reading two
/// whole files is slow and an asset's bytes never change, so each pair is measured once. Instance-wide like
/// <see cref="AudioAsset"/>, and never shown to anyone. The measurement is stored rather than the verdict,
/// so changing the limits needs no new measurement.
/// </summary>
public class AudioAssetComparison
{
    /// <summary>The lower asset id of the pair.</summary>
    public int LowAssetId { get; set; }

    public int HighAssetId { get; set; }

    public double Similarity { get; set; }

    public double WorstStretch { get; set; }

    public int ExtraFrames { get; set; }

    /// <summary>Null when the fingerprints already ruled the pair out, so the audio was not compared.</summary>
    public double? WorstMoment { get; set; }

    public DateTime ComparedAtUtc { get; set; }
}
