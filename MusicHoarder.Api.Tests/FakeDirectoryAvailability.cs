using MusicHoarder.Api.Pipeline;

namespace MusicHoarder.Api.Tests;

/// <summary>Directories that stay as available as the test says.</summary>
internal sealed class FakeDirectoryAvailability(
    string source = "/src", string dest = "/dest", bool sourceAvailable = true, bool destinationAvailable = true)
    : IDirectoryAvailability
{
    public DirectoryAvailabilitySnapshot Current { get; } =
        new(sourceAvailable, destinationAvailable, source, dest, DateTime.UtcNow);

    public Task<DirectoryAvailabilitySnapshot> ProbeNowAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Current);
}
