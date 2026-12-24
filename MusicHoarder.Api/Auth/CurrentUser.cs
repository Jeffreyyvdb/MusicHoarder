namespace MusicHoarder.Api.Auth;

/// <summary>
/// A lightweight projection of <see cref="User"/> attached to <c>HttpContext.Items</c> by
/// <see cref="Middleware.AuthenticationMiddleware"/> and read elsewhere via
/// <see cref="ICurrentUserAccessor"/>.
/// </summary>
public sealed record CurrentUser(
    Guid Id,
    string Email,
    UserRole Role,
    string? DisplayName,
    Capability Capabilities = Capability.None,
    bool HasPassword = false)
{
    public bool IsAdmin => Role == UserRole.Admin;
    public bool IsDemo => Role == UserRole.Demo;
    public bool IsMember => Role == UserRole.Member;

    /// <summary>
    /// The capabilities that actually apply (<see cref="CapabilityDefaults.Effective"/>). Always authorize
    /// against this, never against <see cref="Capabilities"/>.
    /// </summary>
    public Capability Effective => CapabilityDefaults.Effective(Role, Capabilities);

    public bool Can(Capability capability) => (Effective & capability) == capability;
}
