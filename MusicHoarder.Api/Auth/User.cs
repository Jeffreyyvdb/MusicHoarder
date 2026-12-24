using System.ComponentModel.DataAnnotations;

namespace MusicHoarder.Api.Auth;

/// <summary>
/// A login identity. Invite-only — the Admin and Demo rows are created by EF <c>HasData</c> at
/// migration time; <see cref="UserRole.Member"/> rows are the one runtime insert path, created
/// when an admin-minted <see cref="Invite"/> is accepted. <see cref="EmailNormalized"/> is the
/// unique lookup key; <see cref="Email"/> is preserved for display.
/// </summary>
public class User
{
    [Key]
    public Guid Id { get; set; }

    [Required, MaxLength(256)]
    public string Email { get; set; } = string.Empty;

    /// <summary>Uppercase-invariant form of <see cref="Email"/>. Unique.</summary>
    [Required, MaxLength(256)]
    public string EmailNormalized { get; set; } = string.Empty;

    [MaxLength(100)]
    public string? DisplayName { get; set; }

    public UserRole Role { get; set; }

    /// <summary>
    /// What this account may do, as granted by an admin. Do not read this directly to authorize —
    /// go through <see cref="CurrentUser.Can"/>, which folds in the rule that an
    /// <see cref="UserRole.Admin"/> implicitly holds every flag.
    /// </summary>
    public Capability Capabilities { get; set; }

    public bool IsDisabled { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public DateTime? LastLoginAtUtc { get; set; }

    /// <summary>
    /// When the person asked for this account to be deleted, or null. An administrator deletes it by
    /// hand; until then the account works as before and the person can withdraw the request.
    /// </summary>
    public DateTime? DeletionRequestedAtUtc { get; set; }

    /// <summary>
    /// When an administrator deleted this account's data (<see cref="AccountEraser"/>), or null. The row stays
    /// as "Deleted account", because kept rows point at it, and it never becomes an account again: triggers
    /// refuse any change to it and any new row of its own (<see cref="Persistence.DeletedAccountGuard"/>).
    /// </summary>
    public DateTime? DeletedAtUtc { get; set; }

    /// <summary>
    /// ASP.NET Core <c>PasswordHasher&lt;User&gt;</c> hash for local browser password login.
    /// Null for passwordless (magic-link / passkey only) accounts and before first-run setup.
    /// </summary>
    [MaxLength(512)]
    public string? PasswordHash { get; set; }

    public static string Normalize(string email) =>
        email?.Trim().ToUpperInvariant() ?? string.Empty;
}
