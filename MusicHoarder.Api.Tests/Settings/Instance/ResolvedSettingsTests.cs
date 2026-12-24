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
    public void A_value_a_compose_file_bakes_in_is_not_a_pin_and_resolves_to_the_current_baked_default(string key)
    {
        var def = InstanceSettingsHarness.Def(key);
        foreach (var baked in def.ComposeBakedValues)
        {
            var withSaved = Resolve(key, baked, saved: "saved-in-the-app");
            Assert.Equal(SettingSource.Saved, withSaved.Source);
            Assert.Equal("saved-in-the-app", withSaved.Value);

            var withoutSaved = Resolve(key, $" {baked} ");
            Assert.Equal(SettingSource.Default, withoutSaved.Source);
            Assert.Equal(def.ComposeBakedValues[0], withoutSaved.Value);
            Assert.Equal(def.ComposeBakedValues[0], withoutSaved.DefaultValue);
        }
    }

    [Theory]
    [InlineData("LyricsTranslation:Model", "google/gemini-2.5-flash", "google/gemini-3.8-flash")]
    [InlineData("QualityGrading:Model", "deepseek/deepseek-v4-flash", "qwen/qwen4-35b-a3b")]
    public void An_older_compose_file_moves_to_the_current_model(string key, string older, string current)
    {
        var setting = Resolve(key, older);

        Assert.Equal(SettingSource.Default, setting.Source);
        Assert.Equal(current, setting.Value);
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
}
