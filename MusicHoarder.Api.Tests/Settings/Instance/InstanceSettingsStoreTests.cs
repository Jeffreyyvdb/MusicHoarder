using Microsoft.Extensions.Configuration;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Settings.Instance;

namespace MusicHoarder.Api.Tests.Settings.Instance;

public class InstanceSettingsStoreTests
{
    private const string Sentinel = "sentinel-7f3a9c-never-log-me";

    private static readonly string[] NavidromeKeys = ["Navidrome:BaseUrl", "Navidrome:Username", "Navidrome:Password"];

    public static TheoryData<string> AllKeys => InstanceSettingsHarness.AllKeys();

    private static InstanceSetting Row(string key, string? value = null, string? secret = null) =>
        new() { Key = key, Value = value, SecretValue = secret, UpdatedAtUtc = DateTime.UtcNow };

    private static Dictionary<string, string?> Env(params (string Key, string? Value)[] values) =>
        values.ToDictionary(v => v.Key, v => v.Value);

    private static (string Key, string? Value)[] Navidrome(string? url, string? user, string? password) =>
        [("Navidrome:BaseUrl", url), ("Navidrome:Username", user), ("Navidrome:Password", password)];

    [Fact]
    public async Task First_boot_with_an_empty_table_publishes_defaults_only()
    {
        using var h = InstanceSettingsHarness.Create();

        await h.Store.LoadAsync();

        Assert.Empty(h.Store.Current.Problems);
        foreach (var setting in h.Store.Current.Settings)
        {
            Assert.Equal(SettingSource.Default, setting.Source);
            Assert.Equal(setting.Definition.Default, h.ReaderValue(setting.Definition));
        }
    }

    [Fact]
    public void Before_the_load_every_reader_sees_the_operator_value_or_the_default_and_nothing_throws()
    {
        var env = Env(("QualityGrading:Model", "from/the-environment"), ("Navidrome:BaseUrl", ""), ("Resend:ApiKey", ""));
        using var h = InstanceSettingsHarness.Create(env);

        foreach (var type in InstanceSettingsHarness.OptionsTypes)
            _ = h.OptionsOf(type);

        Assert.Equal("from/the-environment", h.Options<QualityGradingOptions>().Model);
        Assert.Equal(new QualityGradingOptions().BaseUrl, h.Options<QualityGradingOptions>().BaseUrl);
        Assert.Equal("", h.Options<NavidromeOptions>().BaseUrl);
        Assert.Equal(SettingSource.Environment, h.Store.Current[InstanceSettingsHarness.Def("QualityGrading:Model")].Source);
    }

    [Fact]
    public async Task Saved_rows_are_applied_at_load_secrets_from_their_own_column()
    {
        using var h = InstanceSettingsHarness.Create(storedRows:
        [
            Row("QualityGrading:Model", value: "saved/model"),
            Row("QualityGrading:ApiKey", secret: "saved-key"),
        ]);

        await h.Store.LoadAsync();

        Assert.Equal("saved/model", h.Options<QualityGradingOptions>().Model);
        Assert.Equal("saved-key", h.Options<QualityGradingOptions>().ApiKey);
        Assert.True(h.Store.Current[InstanceSettingsHarness.Def("QualityGrading:ApiKey")].HasValue);
    }

    [Theory]
    [MemberData(nameof(AllKeys))]
    public async Task A_save_reaches_the_options_monitor_without_a_restart(string key)
    {
        using var h = InstanceSettingsHarness.Create();
        await h.Store.LoadAsync();
        var def = InstanceSettingsHarness.Def(key);
        var group = InstanceSettingsHarness.ValidGroupOf(def);
        var reloadsBefore = h.Reloads;

        var result = await h.Save(group);

        var saved = Assert.IsType<SaveResult.Saved>(result);
        Assert.Same(saved.Settings, h.Store.Current);
        Assert.Equal(reloadsBefore + 1, h.Reloads);
        foreach (var (groupKey, value) in group)
        {
            var groupDef = InstanceSettingsHarness.Def(groupKey);
            Assert.Equal(value, h.ReaderValue(groupDef));
            Assert.Equal(SettingSource.Saved, h.Store.Current[groupDef].Source);
        }
    }

    [Fact]
    public async Task Each_kind_lands_in_its_own_column()
    {
        using var h = InstanceSettingsHarness.Create();
        await h.Store.LoadAsync();

        await h.Save(("QualityGrading:Model", "my/model"), ("QualityGrading:ApiKey", "my-key"));

        var rows = h.Rows().ToDictionary(r => r.Key);
        Assert.Equal(("my/model", null), (rows["QualityGrading:Model"].Value, rows["QualityGrading:Model"].SecretValue));
        Assert.Equal((null, "my-key"), (rows["QualityGrading:ApiKey"].Value, rows["QualityGrading:ApiKey"].SecretValue));
    }

    [Fact]
    public async Task A_navidrome_half_triple_is_rejected_nothing_is_stored_and_no_reader_throws()
    {
        using var h = InstanceSettingsHarness.Create();
        await h.Store.LoadAsync();
        var reloadsBefore = h.Reloads;
        var before = h.Store.Current;

        var result = await h.Save(("Navidrome:Username", "admin"));

        var rejected = Assert.IsType<SaveResult.Rejected>(result);
        Assert.NotEmpty(rejected.Errors);
        Assert.Contains(rejected.Errors, e => e.Message.Contains("Navidrome:BaseUrl", StringComparison.Ordinal));
        Assert.Empty(h.Rows());
        Assert.Same(before, h.Store.Current);
        Assert.Equal(reloadsBefore, h.Reloads);
        Assert.Equal("", h.Options<NavidromeOptions>().Username);
    }

    [Fact]
    public async Task A_navidrome_triple_saves_as_one_unit_and_clears_as_one()
    {
        using var h = InstanceSettingsHarness.Create();
        await h.Store.LoadAsync();

        Assert.IsType<SaveResult.Saved>(await h.Save(Navidrome("http://navidrome:4533", "admin", "pw")));
        Assert.True(h.Options<NavidromeOptions>().IsConfigured);

        var one = await h.Save(("Navidrome:Password", null));
        Assert.IsType<SaveResult.Rejected>(one);
        Assert.True(h.Options<NavidromeOptions>().IsConfigured);
        Assert.Equal(3, h.Rows().Count);

        Assert.IsType<SaveResult.Saved>(await h.Save(Navidrome(null, null, null)));
        Assert.False(h.Options<NavidromeOptions>().IsConfigured);
        Assert.Empty(h.Rows());
    }

    [Fact]
    public async Task A_pinned_navidrome_url_plus_a_saved_username_and_password_is_valid()
    {
        using var h = InstanceSettingsHarness.Create(Env(("Navidrome:BaseUrl", "http://navidrome:4533")));
        await h.Store.LoadAsync();

        var result = await h.Save(("Navidrome:Username", "admin"), ("Navidrome:Password", "pw"));

        Assert.IsType<SaveResult.Saved>(result);
        var options = h.Options<NavidromeOptions>();
        Assert.True(options.IsConfigured);
        Assert.Equal("http://navidrome:4533", options.BaseUrl);
    }

    [Fact]
    public async Task Setting_a_pinned_key_is_rejected_naming_the_variable_and_changes_nothing()
    {
        using var h = InstanceSettingsHarness.Create(Env(("QualityGrading:Model", "from/the-environment")));
        await h.Store.LoadAsync();
        var reloadsBefore = h.Reloads;

        var result = await h.Save(("QualityGrading:Model", "other/model"), ("QualityGrading:BaseUrl", "https://x.example.test"));

        var rejected = Assert.IsType<SaveResult.Rejected>(result);
        var error = Assert.Single(rejected.Errors);
        Assert.Equal("QualityGrading:Model", error.Key);
        Assert.Contains("QUALITY_GRADING_MODEL", error.Message);
        Assert.Contains("QualityGrading__Model", error.Message);
        Assert.Empty(h.Rows());
        Assert.Equal(reloadsBefore, h.Reloads);
        Assert.Equal("from/the-environment", h.Options<QualityGradingOptions>().Model);
    }

    [Fact]
    public async Task Clearing_a_pinned_key_removes_the_hidden_saved_value_and_changes_nothing_visible()
    {
        using var h = InstanceSettingsHarness.Create(
            Env(("QualityGrading:Model", "from/the-environment")),
            [Row("QualityGrading:Model", value: "hidden/saved")]);
        await h.Store.LoadAsync();
        var model = InstanceSettingsHarness.Def("QualityGrading:Model");
        Assert.True(h.Store.Current[model].HasSavedValue);
        Assert.Equal(SettingSource.Environment, h.Store.Current[model].Source);
        var reloadsBefore = h.Reloads;

        var result = await h.Save(("QualityGrading:Model", null));

        Assert.IsType<SaveResult.Saved>(result);
        Assert.Empty(h.Rows());
        Assert.False(h.Store.Current[model].HasSavedValue);
        Assert.Equal("from/the-environment", h.Options<QualityGradingOptions>().Model);
        Assert.Equal(reloadsBefore, h.Reloads);
    }

    [Fact]
    public async Task A_blank_environment_value_does_not_pin_and_a_saved_value_replaces_the_default()
    {
        using var h = InstanceSettingsHarness.Create(Env(("QualityGrading:Model", ""), ("QualityGrading:ApiKey", "")));
        await h.Store.LoadAsync();
        Assert.Equal(new QualityGradingOptions().Model, h.Options<QualityGradingOptions>().Model);

        var result = await h.Save(("QualityGrading:Model", "my/model"), ("QualityGrading:ApiKey", "my-key"));

        Assert.IsType<SaveResult.Saved>(result);
        Assert.Equal("my/model", h.Options<QualityGradingOptions>().Model);
        Assert.Equal("my-key", h.Options<QualityGradingOptions>().ApiKey);
    }

    [Fact]
    public async Task A_compose_baked_value_in_the_environment_does_not_pin()
    {
        using var h = InstanceSettingsHarness.Create(Env(("QualityGrading:Model", "deepseek/deepseek-v4-flash")));
        await h.Store.LoadAsync();

        var result = await h.Save(("QualityGrading:Model", "my/model"));

        Assert.IsType<SaveResult.Saved>(result);
        Assert.Equal("my/model", h.Options<QualityGradingOptions>().Model);
    }

    [Fact]
    public async Task A_stored_half_triple_is_quarantined_at_load_reported_and_kept()
    {
        using var h = InstanceSettingsHarness.Create(storedRows:
        [
            Row("Navidrome:Username", value: "admin"),
            Row("QualityGrading:Model", value: "saved/model"),
        ]);

        await h.Store.LoadAsync();

        var problem = Assert.Single(h.Store.Current.Problems);
        Assert.Equal(["Navidrome:Username"], problem.Keys);
        Assert.Contains("Navidrome:BaseUrl", problem.Reason);
        Assert.Equal("", h.Options<NavidromeOptions>().Username);
        Assert.Equal(SettingSource.Default, h.Store.Current[InstanceSettingsHarness.Def("Navidrome:Username")].Source);
        Assert.Equal("saved/model", h.Options<QualityGradingOptions>().Model);
        Assert.Contains(h.Rows(), r => r.Key == "Navidrome:Username");
    }

    [Fact]
    public async Task Fixing_a_quarantined_group_by_saving_it_whole_brings_it_back()
    {
        using var h = InstanceSettingsHarness.Create(storedRows: [Row("Navidrome:Username", value: "admin")]);
        await h.Store.LoadAsync();

        var result = await h.Save(Navidrome("http://navidrome:4533", "admin", "pw"));

        Assert.IsType<SaveResult.Saved>(result);
        Assert.Empty(h.Store.Current.Problems);
        Assert.True(h.Options<NavidromeOptions>().IsConfigured);
    }

    [Fact]
    public async Task A_quarantine_of_one_options_type_survives_a_save_of_another()
    {
        using var h = InstanceSettingsHarness.Create(storedRows: [Row("Navidrome:Username", value: "admin")]);
        await h.Store.LoadAsync();

        await h.Save(("QualityGrading:Model", "my/model"));

        Assert.Equal(["Navidrome:Username"], Assert.Single(h.Store.Current.Problems).Keys);
        Assert.Equal("", h.Options<NavidromeOptions>().Username);
        Assert.Equal("my/model", h.Options<QualityGradingOptions>().Model);
    }

    [Fact]
    public async Task A_stored_url_that_no_longer_validates_is_quarantined_with_its_group()
    {
        using var h = InstanceSettingsHarness.Create(storedRows:
        [
            Row("Navidrome:BaseUrl", value: "not a url"),
            Row("Navidrome:Username", value: "admin"),
            Row("Navidrome:Password", secret: "pw"),
        ]);

        await h.Store.LoadAsync();

        var problem = Assert.Single(h.Store.Current.Problems);
        Assert.Equal(NavidromeKeys.Order(), problem.Keys.Order());
        Assert.False(h.Options<NavidromeOptions>().IsConfigured);
    }

    [Fact]
    public async Task An_undecryptable_secret_is_reported_and_not_thrown()
    {
        using var h = InstanceSettingsHarness.Create(storedRows:
        [
            Row("QualityGrading:ApiKey", secret: null),
            Row("QualityGrading:Model", value: "saved/model"),
        ]);

        await h.Store.LoadAsync();

        var problem = Assert.Single(h.Store.Current.Problems);
        Assert.Equal(["QualityGrading:ApiKey"], problem.Keys);
        Assert.Contains("decrypted", problem.Reason);
        Assert.Equal("", h.Options<QualityGradingOptions>().ApiKey);
        Assert.Equal("saved/model", h.Options<QualityGradingOptions>().Model);

        Assert.IsType<SaveResult.Saved>(await h.Save(("QualityGrading:ApiKey", "fresh-key")));
        Assert.Empty(h.Store.Current.Problems);
        Assert.Equal("fresh-key", h.Options<QualityGradingOptions>().ApiKey);
    }

    [Fact]
    public async Task An_undecryptable_secret_stays_reported_until_it_is_replaced_or_cleared()
    {
        using var h = InstanceSettingsHarness.Create(storedRows: [Row("QualityGrading:ApiKey", secret: null)]);
        await h.Store.LoadAsync();

        Assert.IsType<SaveResult.Saved>(await h.Save(("QualityGrading:Model", "saved/model")));

        var problem = Assert.Single(h.Store.Current.Problems);
        Assert.Equal(["QualityGrading:ApiKey"], problem.Keys);

        Assert.IsType<SaveResult.Saved>(await h.Save(("QualityGrading:ApiKey", null)));
        Assert.Empty(h.Store.Current.Problems);
    }

    [Fact]
    public async Task A_row_this_build_does_not_know_is_ignored_and_logged_by_key_only()
    {
        using var h = InstanceSettingsHarness.Create(storedRows: [Row("Future:Setting", value: Sentinel)]);

        await h.Store.LoadAsync();

        Assert.Empty(h.Store.Current.Problems);
        Assert.Contains(h.LogLines, l => l.Contains("Future:Setting"));
        Assert.DoesNotContain(h.LogLines, l => l.Contains(Sentinel));
        Assert.Single(h.Rows());
    }

    [Fact]
    public async Task Saving_the_same_edit_twice_reloads_once()
    {
        using var h = InstanceSettingsHarness.Create();
        await h.Store.LoadAsync();
        var before = h.Reloads;

        await h.Save(("QualityGrading:Model", "my/model"));
        await h.Save(("QualityGrading:Model", "my/model"));

        Assert.Equal(before + 1, h.Reloads);
        Assert.Equal("my/model", h.Options<QualityGradingOptions>().Model);
        Assert.Single(h.Rows());
    }

    [Fact]
    public async Task A_secret_can_be_replaced_and_cleared()
    {
        using var h = InstanceSettingsHarness.Create();
        await h.Store.LoadAsync();

        await h.Save(("Resend:ApiKey", "first"));
        await h.Save(("Resend:ApiKey", "second"));
        Assert.Equal("second", h.Options<MusicHoarder.Api.Auth.ResendOptions>().ApiKey);

        await h.Save(("Resend:ApiKey", null));
        Assert.Equal("", h.Options<MusicHoarder.Api.Auth.ResendOptions>().ApiKey);
        Assert.Empty(h.Rows());
        Assert.False(h.Store.Current[InstanceSettingsHarness.Def("Resend:ApiKey")].HasValue);
    }

    [Fact]
    public async Task Saved_values_survive_a_restart_and_the_environment_then_wins_over_them()
    {
        using var first = InstanceSettingsHarness.Create();
        await first.Store.LoadAsync();
        await first.Save(("QualityGrading:Model", "saved/model"), ("QualityGrading:ApiKey", "saved-key"));

        using var second = first.Restart(Env(("QualityGrading:Model", "from/the-environment")));
        await second.Store.LoadAsync();

        Assert.Equal("from/the-environment", second.Options<QualityGradingOptions>().Model);
        Assert.Equal("saved-key", second.Options<QualityGradingOptions>().ApiKey);
        Assert.True(second.Store.Current[InstanceSettingsHarness.Def("QualityGrading:Model")].HasSavedValue);
    }

    [Fact]
    public async Task No_secret_value_reaches_a_log_line_or_a_problem_through_load_save_and_rejection()
    {
        using var h = InstanceSettingsHarness.Create(
            Env(("QualityGrading:ApiKey", Sentinel + "-env")),
            [Row("Navidrome:Password", secret: Sentinel + "-stored")]);

        await h.Store.LoadAsync();
        await h.Save(("Resend:ApiKey", Sentinel + "-saved"));
        await h.Save(("QualityGrading:ApiKey", Sentinel + "-pinned"));
        await h.Save(("Navidrome:Password", Sentinel + "-half"), ("Navidrome:Username", "admin"));
        await h.Save(("Resend:ApiKey", null));

        Assert.NotEmpty(h.LogLines);
        Assert.DoesNotContain(h.LogLines, l => l.Contains(Sentinel));
        Assert.DoesNotContain(h.Store.Current.Problems, p => p.Reason.Contains(Sentinel));
        Assert.DoesNotContain(h.Store.Current.Settings, s => s.ToString()!.Contains(Sentinel));
    }

    [Fact]
    public async Task An_invalid_operator_configuration_does_not_make_the_load_throw_so_startup_validation_reports_it()
    {
        using var h = InstanceSettingsHarness.Create(
            Env(("MusicEnricher:AutoDownloadWishlist", "true"), ("MusicEnricher:EnableWishlistDownloads", "false")),
            [Row("MusicEnricher:AcoustIdApiKey", secret: "saved-key")]);

        await h.Store.LoadAsync();

        Assert.Equal(SettingSource.Saved, h.Store.Current[InstanceSettingsHarness.Def("MusicEnricher:AcoustIdApiKey")].Source);
        Assert.Empty(h.Store.Current.Problems);
        Assert.ThrowsAny<Exception>(() => h.Options<MusicEnricherOptions>());
        Assert.Contains(h.LogLines, l => l.Contains("rejected the reloaded configuration"));
    }

    [Fact]
    public async Task Loading_when_a_later_source_overrides_the_overlay_fails_loudly()
    {
        using var h = InstanceSettingsHarness.Create();
        ((IConfigurationBuilder)h.Configuration)
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Unrelated:Key"] = "x" });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => h.Store.LoadAsync());

        Assert.Contains("last configuration source", ex.Message);
    }
}
