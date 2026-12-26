using System.Text.Json.Serialization;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Pipeline;
using MusicHoarder.Api.Settings.Instance;

namespace MusicHoarder.Api.Endpoints;

public static class InstanceSettingsEndpoints
{
    public static IEndpointRouteBuilder MapInstanceSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        // No AllowDemoRead: this is instance-wide credential state, and the demo account is a stranger.
        var group = app.MapGroup("/api/settings/instance").WithTags("Settings").RequireAdmin();

        group.MapGet("", (InstanceSettingsStore store) => Results.Ok(InstanceSettingsResponse.From(store.Current)))
            .WithName("GetInstanceSettings")
            .WithSummary("The settings an admin can set from the app, which of them the environment pins, and where each value comes from. Never returns a secret's value.");

        group.MapPut("", async (
                InstanceSettingsSaveRequest? body,
                InstanceSettingsStore store,
                HttpContext httpContext,
                CancellationToken ct) =>
            {
                if (body?.Values is null)
                    return Results.BadRequest(new InstanceSettingsRejection("Request body required.", []));

                if (!SettingsEdit.TryParse(body.Values, out var edit, out var errors))
                    return Results.BadRequest(new InstanceSettingsRejection("Some values are not valid.", errors));

                var touchesPaths = edit.Edits.Keys.Any(d => d.Group == SettingGroup.Paths);
                if (touchesPaths)
                {
                    var jobManager = httpContext.RequestServices.GetService<JobManager>();
                    if (jobManager is not null
                        && (jobManager.GetRunStatus(JobType.Scan) == JobRunStatus.Running
                            || jobManager.GetRunStatus(JobType.Build) == JobRunStatus.Running))
                    {
                        const string conflictMessage =
                            "Cannot change library paths while a scan or library build job is running. Pause or stop active jobs first.";
                        return Results.Conflict(new InstanceSettingsRejection(
                            conflictMessage,
                            [new SettingError(null, conflictMessage)]));
                    }
                }

                var result = await store.SaveAsync(edit, ct);
                if (result is SaveResult.Rejected rejected)
                    return Results.BadRequest(new InstanceSettingsRejection("Not saved.", rejected.Errors));

                if (result is SaveResult.Saved saved)
                {
                    DirectoryAvailabilitySnapshot? pathHealth = null;
                    if (touchesPaths)
                    {
                        var availability = httpContext.RequestServices.GetService<IDirectoryAvailability>();
                        if (availability is not null)
                            pathHealth = await availability.ProbeNowAsync(ct);
                    }
                    return Results.Ok(InstanceSettingsResponse.From(saved.Settings, pathHealth));
                }

                throw new InvalidOperationException("Unknown save result.");
            })
            .WithName("UpdateInstanceSettings")
            .WithSummary("Saves instance settings all together or not at all. An absent key is untouched, null or blank clears it, and a key the environment pins is refused.");

        return app;
    }
}

/// <summary><c>{ "values": { "Navidrome:BaseUrl": "http://navidrome:4533", "QualityGrading:ApiKey": null } }</c>.
/// Absent is untouched, null or blank clears, text sets. The whole body is applied or none of it, so
/// a client sends a group's fields together.</summary>
public sealed record InstanceSettingsSaveRequest(Dictionary<string, string?>? Values);

/// <param name="Key">For example <c>QualityGrading:Model</c>.</param>
/// <param name="Group"><c>paths | acoustid | email | ai-grading | lyrics | navidrome | lastfm</c></param>
/// <param name="Kind"><c>text | url | email | secret | path</c></param>
/// <param name="Source"><c>environment | saved | default</c></param>
/// <param name="HasValue">Whether the effective value is non-blank.</param>
/// <param name="HasSavedValue">A usable saved value exists, even when the environment hides it.</param>
/// <param name="Value">The effective value; always null for a secret.</param>
/// <param name="DefaultValue">For a placeholder; null for a secret.</param>
/// <param name="PinnedBy">Only when <paramref name="Source"/> is <c>environment</c>.</param>
public sealed record InstanceSettingView(
    string Key, string Group, string Kind, string Source,
    bool HasValue, bool HasSavedValue, string? Value, string? DefaultValue, PinView? PinnedBy);

/// <param name="Variable">The variable a compose user sets, e.g. <c>QUALITY_GRADING_MODEL</c>.</param>
/// <param name="ConfigVariable">The same setting for a deployment that is not the published compose, e.g. <c>QualityGrading__Model</c>.</param>
public sealed record PinView(string Variable, string ConfigVariable);

public sealed record InstanceSettingsResponse(
    IReadOnlyList<InstanceSettingView> Settings,
    IReadOnlyList<SettingsProblem> Problems,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    DirectoryAvailabilitySnapshot? PathHealth = null)
{
    /// <summary>The one mapper to the wire, and the only reader of a setting's value outside the
    /// configuration overlay. A secret's value never leaves it.</summary>
    public static InstanceSettingsResponse From(ResolvedSettings settings, DirectoryAvailabilitySnapshot? pathHealth = null) => new(
        [.. settings.Settings.Select(s => new InstanceSettingView(
            s.Definition.Key,
            Group(s.Definition.Group),
            Kind(s.Definition.Kind),
            Source(s.Source),
            s.HasValue,
            s.HasSavedValue,
            s.Definition.IsSecret ? null : s.Value,
            s.Definition.IsSecret ? null : s.DefaultValue,
            s.PinnedByDefinition is { } pin ? new PinView(pin.ComposeVariable, pin.ConfigVariable) : null))],
        settings.Problems,
        pathHealth);

    private static string Group(SettingGroup group) => group switch
    {
        SettingGroup.Paths => "paths",
        SettingGroup.AcoustId => "acoustid",
        SettingGroup.Email => "email",
        SettingGroup.AiGrading => "ai-grading",
        SettingGroup.Lyrics => "lyrics",
        SettingGroup.Navidrome => "navidrome",
        SettingGroup.LastFm => "lastfm",
        _ => throw new ArgumentOutOfRangeException(nameof(group)),
    };

    private static string Kind(SettingKind kind) => kind switch
    {
        SettingKind.Text => "text",
        SettingKind.Url => "url",
        SettingKind.Email => "email",
        SettingKind.Secret => "secret",
        SettingKind.Path => "path",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static string Source(SettingSource source) => source switch
    {
        SettingSource.Environment => "environment",
        SettingSource.Saved => "saved",
        SettingSource.Default => "default",
        _ => throw new ArgumentOutOfRangeException(nameof(source)),
    };
}

public sealed record InstanceSettingsRejection(string Message, IReadOnlyList<SettingError> Errors);
