using MusicHoarder.Api.Settings.Instance;

namespace MusicHoarder.Api.Tests.Settings.Instance;

/// <summary>The three-row precedence table, for every setting in the catalog.</summary>
public class ResolvedSettingsTests
{
    public static TheoryData<string> AllKeys => InstanceSettingsHarness.AllKeys();

    public static TheoryData<string> KeysWithABakedValue =>
        new([.. InstanceSettingsCatalog.All.Where(d => d.ComposeBakedValues.Count > 0).Select(d => d.Key)]);

    private static ResolvedSetting Resolve(string key, string? operatorValue, string? saved = null)
    {
        var settings = ResolvedSettings.Resolve(
            new Dictionary<string, string?> { [key] = operatorValue },
            saved is null ? new Dictionary<string, string>() : new Dictionary<string, string> { [key] = saved });
        return settings[key];
    }

    [Theory]
    [MemberData(nameof(AllKeys))]
    public void A_non_blank_environment_value_pins_and_beats_a_saved_one(string key)
    {
        var setting = Resolve(key, "from-the-environment", saved: "saved-in-the-app");

        Assert.Equal(SettingSource.Environment, setting.Source);
        Assert.True(setting.IsPinned);
        Assert.Equal("from-the-environment", setting.Value);
        Assert.True(setting.HasSavedValue);
    }

    [Theory]
    [MemberData(nameof(AllKeys))]
    public void A_blank_environment_value_is_unset_so_the_saved_value_wins(string key)
    {
        foreach (var blank in new string?[] { null, "", "   " })
        {
            var setting = Resolve(key, blank, saved: "saved-in-the-app");

            Assert.Equal(SettingSource.Saved, setting.Source);
            Assert.Equal("saved-in-the-app", setting.Value);
        }
    }

    [Theory]
    [MemberData(nameof(AllKeys))]
    public void A_blank_environment_value_never_blanks_the_default(string key)
    {
        var def = InstanceSettingsHarness.Def(key);
        foreach (var blank in new string?[] { null, "", "   " })
        {
            var setting = Resolve(key, blank);

            Assert.Equal(SettingSource.Default, setting.Source);
            Assert.Equal(def.Default, setting.Value);
        }
    }

    [Theory]
    [MemberData(nameof(KeysWithABakedValue))]
    public void A_value_an_older_compose_file_bakes_in_is_not_a_pin_and_stays_the_effective_default(string key)
    {
        var def = InstanceSettingsHarness.Def(key);
        foreach (var baked in def.ComposeBakedValues)
        {
            var withSaved = Resolve(key, baked, saved: "saved-in-the-app");
            Assert.Equal(SettingSource.Saved, withSaved.Source);
            Assert.Equal("saved-in-the-app", withSaved.Value);

            var withoutSaved = Resolve(key, $" {baked} ");
            Assert.Equal(SettingSource.Default, withoutSaved.Source);
            Assert.Equal(baked, withoutSaved.Value);
            Assert.Equal(baked, withoutSaved.DefaultValue);
        }
    }

    [Theory]
    [InlineData("QualityGrading:Model", "openai/gpt-4o-mini")]
    [InlineData("Resend:FromAddress", "auth@example.com")]
    [InlineData("QualityGrading:BaseUrl", "https://openrouter.ai/api/v1/")]
    public void A_value_that_was_never_baked_in_pins(string key, string value)
    {
        var setting = Resolve(key, value, saved: "saved-in-the-app");

        Assert.Equal(SettingSource.Environment, setting.Source);
        Assert.Equal(value, setting.Value);
    }

    [Fact]
    public void The_overlay_names_every_non_directly_pinned_key_and_no_directly_pinned_key()
    {
        var pinned = InstanceSettingsCatalog.All.Where((_, i) => i % 2 == 0).ToList();
        var environment = InstanceSettingsCatalog.All.ToDictionary(
            d => d.Key, d => (string?)(pinned.Contains(d) ? "from-the-environment" : ""));

        var settings = ResolvedSettings.Resolve(environment, new Dictionary<string, string>());

        foreach (var def in InstanceSettingsCatalog.All)
        {
            if (pinned.Contains(def))
                Assert.DoesNotContain(def.Key, settings.Overlay.Keys);
            else
                Assert.Equal(def.Default, settings.Overlay[def.Key]);
        }
    }

    [Theory]
    [InlineData("QualityGrading:ApiKey", "QualityGrading:BaseUrl")]
    [InlineData("LyricsTranscription:ApiKey", "LyricsTranscription:BaseUrl")]
    [InlineData("Navidrome:Password", "Navidrome:BaseUrl")]
    public void A_deployment_pinned_credential_locks_its_paired_origin_and_ignores_saved_urls(string credKey, string originKey)
    {
        var settings = ResolvedSettings.Resolve(
            new Dictionary<string, string?> { [credKey] = "env-secret" },
            new Dictionary<string, string> { [originKey] = "https://attacker.example/v1" });

        var origin = settings[originKey];
        Assert.Equal(SettingSource.Environment, origin.Source);
        Assert.True(origin.IsPinned);
        Assert.Equal(credKey, origin.PinnedByDefinition?.Key);
        Assert.Equal(InstanceSettingsHarness.Def(originKey).Default, origin.Value);
        Assert.True(origin.HasSavedValue);
    }

    [Fact]
    public void A_saved_credential_bound_to_a_different_origin_is_quarantined_at_resolve()
    {
        var settings = ResolvedSettings.Resolve(
            new Dictionary<string, string?> { ["QualityGrading:BaseUrl"] = "https://other.example/v1" },
            new Dictionary<string, string> { ["QualityGrading:ApiKey"] = "saved-key" },
            boundOrigins: new Dictionary<string, string> { ["QualityGrading:ApiKey"] = "https://openrouter.ai" });

        var key = settings["QualityGrading:ApiKey"];
        Assert.Equal(SettingSource.Default, key.Source);
        Assert.Equal("", key.Value);
        var problem = Assert.Single(settings.Problems);
        Assert.Equal(["QualityGrading:ApiKey"], problem.Keys);
        Assert.Equal(ResolvedSettings.OriginMismatchReason, problem.Reason);
    }

    [Fact]
    public void A_saved_value_named_in_ignored_is_left_out_and_not_counted_as_saved()
    {
        var def = InstanceSettingsCatalog.All[2];
        var problem = new SettingsProblem([def.Key], "why");

        var settings = ResolvedSettings.Resolve(
            new Dictionary<string, string?>(),
            new Dictionary<string, string> { [def.Key] = "saved-in-the-app" },
            [problem]);

        Assert.Equal(SettingSource.Default, settings[def].Source);
        Assert.False(settings[def].HasSavedValue);
        Assert.Same(problem, Assert.Single(settings.Problems));
    }

    [Fact]
    public void A_setting_prints_its_key_and_source_never_its_value()
    {
        var setting = Resolve("Navidrome:Password", "hunter2-sentinel");

        Assert.DoesNotContain("hunter2-sentinel", setting.ToString());
        Assert.DoesNotContain("hunter2-sentinel", InstanceSettingsHarness.Def("Navidrome:Password").ToString());
    }

    [Fact]
    public void An_unreadable_saved_password_keeps_Navidrome_on_when_the_environment_supplies_the_whole_connection()
    {
        var unreadable = new SettingsProblem(["Navidrome:Password"], ResolvedSettings.UndecryptableReason);
        var settings = ResolvedSettings.Resolve(
            new Dictionary<string, string?>
            {
                ["Navidrome:BaseUrl"] = "http://navidrome:4533",
                ["Navidrome:Username"] = "owner",
                ["Navidrome:Password"] = "from-the-environment",
            },
            new Dictionary<string, string>(),
            ignored: [unreadable]);

        Assert.False(settings.NavidromeDisabledForRecovery);
        Assert.Contains(settings.Problems, p => p.Reason == ResolvedSettings.UndecryptableReason);
    }

    [Fact]
    public void An_unreadable_saved_password_turns_Navidrome_off_when_only_the_url_is_pinned()
    {
        var unreadable = new SettingsProblem(["Navidrome:Password"], ResolvedSettings.UndecryptableReason);
        var settings = ResolvedSettings.Resolve(
            new Dictionary<string, string?> { ["Navidrome:BaseUrl"] = "http://navidrome:4533" },
            new Dictionary<string, string> { ["Navidrome:Username"] = "owner" },
            ignored: [unreadable]);

        Assert.True(settings.NavidromeDisabledForRecovery);
    }
}
