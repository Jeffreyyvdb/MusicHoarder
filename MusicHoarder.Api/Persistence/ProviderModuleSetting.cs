using System.ComponentModel.DataAnnotations;

namespace MusicHoarder.Api.Persistence;

/// <summary>
/// Persisted admin runtime override for a single provider module (<see cref="Providers.ProviderModuleIds"/>).
/// Any null field inherits the configured default from options/environment, so removing or nulling a row
/// cleanly returns that provider to its server default without a restart.
/// </summary>
public class ProviderModuleSetting
{
    [Key]
    [MaxLength(128)]
    public string ModuleId { get; set; } = string.Empty;

    /// <summary>Admin enabled/disabled override; null inherits the configured default.</summary>
    public bool? Enabled { get; set; }

    /// <summary>Admin fallback priority override (lower runs first); null inherits the configured default.</summary>
    public int? Priority { get; set; }

    public DateTime UpdatedAtUtc { get; set; }
}
