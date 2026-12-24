namespace MusicHoarder.Api.Persistence;

/// <summary>
/// Marks a migration that takes away something the schema had, and says why the version that is still
/// running can do without it: usually the release that stopped using it. See <c>MigrationRulesTests</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class BreaksRunningVersionAttribute(string whyItIsSafe) : Attribute
{
    public string WhyItIsSafe { get; } = whyItIsSafe;
}
