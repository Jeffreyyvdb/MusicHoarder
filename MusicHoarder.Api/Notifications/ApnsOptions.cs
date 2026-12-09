using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace MusicHoarder.Api.Notifications;

/// <summary>
/// Notifications for the iPhone app, through Apple's push service (APNs). Off until an operator
/// who builds the app sets <see cref="TeamId"/>, <see cref="KeyId"/> and <see cref="PrivateKey"/>
/// (an APNs auth key of their Apple developer team, see <c>mobile/README.md</c>); browsers get
/// their notifications through Web Push either way. Setting only some of the three fails startup.
/// </summary>
public class ApnsOptions
{
    public const string SectionName = "Apns";
    public const string DefaultBundleId = "com.musichoarder.app";

    /// <summary>The Apple developer team the app is signed by (10 characters).</summary>
    public string TeamId { get; set; } = string.Empty;

    /// <summary>The id of the APNs auth key (10 characters, in the .p8 file's name).</summary>
    public string KeyId { get; set; } = string.Empty;

    /// <summary>
    /// The app's bundle id. APNs delivers only to the app it names, so an app built under another
    /// id is refused its registration.
    /// </summary>
    public string BundleId { get; set; } = DefaultBundleId;

    /// <summary>
    /// The contents of the .p8 file. A secret: environment or user-secrets only. Taken as the
    /// whole PEM, as the PEM with its line breaks written <c>\n</c>, or as its base64 body alone.
    /// </summary>
    public string PrivateKey { get; set; } = string.Empty;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(TeamId) && !string.IsNullOrWhiteSpace(KeyId) && !string.IsNullOrWhiteSpace(PrivateKey);

    /// <summary>The bundle id in use: a deployment that passes the setting through empty gets the default.</summary>
    public string Topic => string.IsNullOrWhiteSpace(BundleId) ? DefaultBundleId : BundleId.Trim();
}

/// <summary>Reads an APNs auth key (.p8: a PKCS#8 P-256 private key) however it was pasted into a setting.</summary>
public static partial class ApnsKey
{
    [GeneratedRegex("-----[A-Z ]+-----")]
    private static partial Regex PemBoundary();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    /// <summary>The signing key, or null when <paramref name="privateKey"/> is not a P-256 private key.</summary>
    public static ECDsa? TryImport(string? privateKey)
    {
        if (string.IsNullOrWhiteSpace(privateKey)) return null;

        // An environment file keeps a PEM on one line by writing its line breaks as "\n".
        var text = privateKey.Replace("\\n", "\n", StringComparison.Ordinal).Trim().Trim('"', '\'');
        var body = Whitespace().Replace(PemBoundary().Replace(text, string.Empty), string.Empty);

        var key = ECDsa.Create();
        try
        {
            key.ImportPkcs8PrivateKey(Convert.FromBase64String(body), out _);
            if (key.KeySize == 256) return key;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            // Not a key: the caller says which setting is wrong, never what it held.
        }
        key.Dispose();
        return null;
    }
}

/// <summary>
/// All-or-nothing validation for <see cref="ApnsOptions"/>: blank (the app's notifications off)
/// always boots, and a half-filled or unreadable key fails fast instead of every notification to
/// the app failing quietly later.
/// </summary>
public sealed class ApnsOptionsValidator : IValidateOptions<ApnsOptions>
{
    public ValidateOptionsResult Validate(string? name, ApnsOptions o)
    {
        var anySet = !string.IsNullOrWhiteSpace(o.TeamId)
            || !string.IsNullOrWhiteSpace(o.KeyId)
            || !string.IsNullOrWhiteSpace(o.PrivateKey);
        if (!anySet)
            return ValidateOptionsResult.Success;

        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(o.TeamId))
            errors.Add("Apns:TeamId is required when an APNs key is set (the Apple developer team id).");
        if (string.IsNullOrWhiteSpace(o.KeyId))
            errors.Add("Apns:KeyId is required when an APNs key is set (the key id in the .p8 file's name).");
        if (string.IsNullOrWhiteSpace(o.PrivateKey))
        {
            errors.Add("Apns:PrivateKey is required when Apns:TeamId or Apns:KeyId is set (the contents of the .p8 file).");
        }
        else
        {
            using var key = ApnsKey.TryImport(o.PrivateKey);
            if (key is null)
                errors.Add("Apns:PrivateKey is not an APNs auth key. Paste the contents of the .p8 file: the whole PEM, the PEM with line breaks written \\n, or its base64 body on one line.");
        }

        return errors.Count > 0 ? ValidateOptionsResult.Fail(errors) : ValidateOptionsResult.Success;
    }
}
