using System.Linq.Expressions;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Persistence;

/// <summary>Rules about the EF model as a whole, so a new entity or column cannot quietly break them.</summary>
public class ModelRulesTests
{
    private static MusicHoarderDbContext NewDiContext() =>
        new(
            new DbContextOptionsBuilder<MusicHoarderDbContext>().UseNpgsql("Host=unused").Options,
            new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser),
            new SecretColumnProtector(new EphemeralDataProtectionProvider()));

    [Fact]
    public void The_model_has_no_changes_a_migration_has_not_captured()
    {
        using var db = new MusicHoarderDbContext(
            new DbContextOptionsBuilder<MusicHoarderDbContext>().UseNpgsql("Host=unused").Options);

        Assert.False(
            db.Database.HasPendingModelChanges(),
            "The EF model differs from the latest migration snapshot. Schema changes always go through a migration: "
            + "run `dotnet ef migrations add <Name> --project MusicHoarder.Api` from the repo root and commit it, "
            + "because production applies only migrations at startup and ships no manual SQL.");
    }

    private static readonly Regex CredentialName = new(
        "(Secret|Token|Password|ApiKey|SessionKey)$|^(SecretValue|Content|Cookies?)$", RegexOptions.IgnoreCase);

    // Hashes and capability tokens that are not credentials to anything else.
    private static readonly Dictionary<string, string> NotACredential = new()
    {
        ["SongShare.Token"] = "a public capability: the token in the URL is the whole share, and it must be queryable",
        ["ApnsDevice.Token"] = "an address, not a credential: Apple delivers to it only for a request signed with the server's APNs key, and it must be queryable",
    };

    // Tables created after encryption existed have no rows written in plain text to rewrite.
    private static readonly Dictionary<string, string> NoLegacyRows = new()
    {
        ["InstanceSetting.SecretValue"] = "the table is newer than ProtectedStringConverter",
        ["YouTubeCookieJar.Content"] = "the table is newer than ProtectedStringConverter",
        ["UserScrobbleSettings.LastFmSessionKey"] = "the table is newer than ProtectedStringConverter",
        ["UserScrobbleSettings.ListenBrainzToken"] = "the table is newer than ProtectedStringConverter",
        ["SubsonicAppToken.Token"] = "the table is newer than ProtectedStringConverter",
    };

    [Fact]
    public void Every_credential_column_is_encrypted_at_rest()
    {
        using var db = NewDiContext();

        var found = new List<string>();
        var unprotected = new List<string>();
        foreach (var entity in db.Model.GetEntityTypes())
            foreach (var property in entity.GetProperties())
            {
                if (property.ClrType != typeof(string) || !CredentialName.IsMatch(property.Name)
                    || property.Name.EndsWith("Hash", StringComparison.Ordinal))
                    continue;
                var key = $"{entity.ClrType.Name}.{property.Name}";
                if (NotACredential.ContainsKey(key))
                    continue;
                found.Add(key);
                if (property.GetValueConverter() is not ProtectedStringConverter)
                    unprotected.Add(key);
            }

        Assert.True(found.Count >= 5, $"The credential column scan found only {found.Count} (expected the Spotify trio, InstanceSetting.SecretValue and YouTubeCookieJar.Content); the name pattern has drifted from the model.");
        Assert.True(
            unprotected.Count == 0,
            $"Columns that look like credentials are stored in plain text: {string.Join(", ", unprotected)}. "
            + "A column holding a token, secret, password or cookie takes ProtectedStringConverter in OnModelCreating "
            + "so a database dump alone holds no usable credential; if it is a hash or a public capability token, "
            + "add it to NotACredential in this test with the reason.");
    }

    [Fact]
    public void Encrypted_columns_on_older_tables_are_rewritten_at_startup()
    {
        using var db = NewDiContext();
        var legacySource = File.ReadAllText(FindRepoFile("MusicHoarder.Api/Persistence/LegacySecretColumns.cs"));

        var missing = new List<string>();
        foreach (var entity in db.Model.GetEntityTypes())
            foreach (var property in entity.GetProperties())
            {
                if (property.GetValueConverter() is not ProtectedStringConverter)
                    continue;
                var key = $"{entity.ClrType.Name}.{property.Name}";
                if (NoLegacyRows.ContainsKey(key))
                    continue;
                // Found by the legacy-row query and marked modified on each row it found.
                if (!legacySource.Contains($"s.{property.Name} != null", StringComparison.Ordinal)
                    || !legacySource.Contains($"Property(s => s.{property.Name}).IsModified = true", StringComparison.Ordinal))
                    missing.Add(key);
            }

        Assert.True(
            missing.Count == 0,
            $"Encrypted columns missing from LegacySecretColumns: {string.Join(", ", missing)}. "
            + "Rows written before a column was encrypted stay plain text until something rewrites them, "
            + "so a column added to an existing table is listed in LegacySecretColumns.ProtectAsync; "
            + "a column on a new table goes in NoLegacyRows here with that reason.");
    }

    [Fact]
    public void Query_filters_never_mention_grants()
    {
        using var db = NewDiContext();

        var offenders = new List<string>();
        foreach (var entity in db.Model.GetEntityTypes())
            foreach (var filter in entity.GetDeclaredQueryFilters())
            {
                if (filter.Expression is null)
                    continue;
                var finder = new GrantFinder(entity.ClrType);
                finder.Visit(filter.Expression);
                if (finder.Found is not null)
                    offenders.Add($"{entity.ClrType.Name} filter '{filter.Key ?? "default"}' mentions {finder.Found}");
            }

        Assert.True(
            offenders.Count == 0,
            $"{string.Join("; ", offenders)}. A query filter must read only the caller's own id: the compiled model is shared "
            + "by every account, so a grant baked into a filter goes stale the moment one is revoked. "
            + "Cross-tenant reads go through ILibraryScopeResolver, which re-scopes explicitly to a named grantor.");
    }

    [Fact]
    public void The_grant_scan_sees_a_filter_that_mentions_a_grant()
    {
        Expression<Func<LibraryShareGrant, bool>> bad = g => g.OwnerUserId == Guid.Empty;
        var finder = new GrantFinder(typeof(SongMetadata));
        finder.Visit(bad);
        Assert.NotNull(finder.Found);
    }

    private sealed class GrantFinder(Type self) : ExpressionVisitor
    {
        public string? Found { get; private set; }

        private void Check(Type? type)
        {
            if (Found is null && type is not null && type != self && type.Name.Contains("Grant", StringComparison.Ordinal))
                Found = type.Name;
        }

        public override Expression? Visit(Expression? node)
        {
            Check(node?.Type);
            if (node is MemberExpression { Member: var member })
            {
                Check(member.DeclaringType);
                Check((member as System.Reflection.PropertyInfo)?.PropertyType);
            }
            if (node is MethodCallExpression call)
            {
                Check(call.Method.DeclaringType);
                foreach (var arg in call.Method.GetGenericArguments())
                    Check(arg);
            }
            return base.Visit(node);
        }
    }

    private static string FindRepoFile(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate))
                return candidate;
        }
        throw new FileNotFoundException(relative);
    }
}
