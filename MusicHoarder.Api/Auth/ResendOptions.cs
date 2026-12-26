namespace MusicHoarder.Api.Auth;

public class ResendOptions
{
    public const string SectionName = "Resend";

    /// <summary>
    /// Resend API key. When empty the magic-link sender falls back to logging the link to the
    /// console — fine for local dev, fine for first boot before keys are configured.
    /// </summary>
    public string ApiKey { get; set; } = string.Empty;

    public const string PlaceholderAddress = "noreply@musichoarder.local";

    /// <summary>
    /// "From" address (e.g. <c>auth@yourdomain.com</c>). Must be on a domain you've verified
    /// in the Resend dashboard.
    /// </summary>
    public string FromAddress { get; set; } = PlaceholderAddress;

    public static bool IsValidSender(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl))
            return false;

        if (!System.Net.Mail.MailAddress.TryCreate(value, out var address))
            return false;

        if (string.IsNullOrWhiteSpace(address.User) || string.IsNullOrWhiteSpace(address.Host))
            return false;

        var host = address.Host;
        return host.Contains('.')
            && !host.StartsWith('.')
            && !host.EndsWith('.')
            && !host.Contains("..", StringComparison.Ordinal)
            && !host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(address.Address, PlaceholderAddress, StringComparison.OrdinalIgnoreCase);
    }

    public bool CanSend => !string.IsNullOrWhiteSpace(ApiKey) && IsValidSender(FromAddress);
}
