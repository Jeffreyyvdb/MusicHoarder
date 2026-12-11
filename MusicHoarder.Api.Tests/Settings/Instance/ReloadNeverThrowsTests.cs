using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Settings.Instance;

namespace MusicHoarder.Api.Tests.Settings.Instance;

/// <summary>
/// The failure this design must never have: after a save or a load, a running reader of
/// <c>IOptionsMonitor&lt;T&gt;.CurrentValue</c> throws <see cref="OptionsValidationException"/>. These
/// run the real options registrations and validators, so the validator the store consults is checked
/// against the pipeline the readers go through.
/// </summary>
public class ReloadNeverThrowsTests
{
    public static TheoryData<string> AllKeys => InstanceSettingsHarness.AllKeys();

    public static TheoryData<bool, bool, bool> NavidromeSubsets
    {
        get
        {
            var data = new TheoryData<bool, bool, bool>();
            for (var mask = 0; mask < 8; mask++)
                data.Add((mask & 1) != 0, (mask & 2) != 0, (mask & 4) != 0);
            return data;
        }
    }

    private static void AssertNoReaderThrows(InstanceSettingsHarness h)
    {
        foreach (var type in InstanceSettingsHarness.OptionsTypes)
            _ = h.OptionsOf(type);
    }

    [Theory]
    [MemberData(nameof(AllKeys))]
    public async Task A_single_key_saved_valid_or_cleared_leaves_every_reader_working(string key)
    {
        using var h = InstanceSettingsHarness.Create();
        await h.Store.LoadAsync();
        var def = InstanceSettingsHarness.Def(key);

        await h.Save((key, InstanceSettingsHarness.ValidValue(def)));
        AssertNoReaderThrows(h);

        await h.Save((key, null));
        AssertNoReaderThrows(h);

        await h.Save(InstanceSettingsHarness.ValidGroupOf(def));
        AssertNoReaderThrows(h);

        await h.Save([.. InstanceSettingsHarness.ValidGroupOf(def).Select(v => (v.Key, (string?)null))]);
        AssertNoReaderThrows(h);
    }

    [Theory]
    [MemberData(nameof(NavidromeSubsets))]
    public async Task Every_subset_of_the_navidrome_triple_saved_or_refused_leaves_every_reader_working(bool url, bool user, bool password)
    {
        using var h = InstanceSettingsHarness.Create();
        await h.Store.LoadAsync();
        var navidrome = InstanceSettingsHarness.ValidGroupOf(InstanceSettingsHarness.Def("Navidrome:BaseUrl"));
        var present = new[] { url, user, password };

        var result = await h.Save([.. navidrome.Where((_, i) => present[i])]);

        var saved = result is SaveResult.Saved;
        Assert.Equal(present.All(p => p) || present.All(p => !p), saved);
        AssertNoReaderThrows(h);
        if (!saved)
            Assert.Empty(h.Rows());
    }

    [Theory]
    [MemberData(nameof(NavidromeSubsets))]
    public async Task A_stored_subset_of_the_navidrome_triple_never_reaches_a_reader_at_load(bool url, bool user, bool password)
    {
        var navidrome = InstanceSettingsHarness.ValidGroupOf(InstanceSettingsHarness.Def("Navidrome:BaseUrl"));
        var present = new[] { url, user, password };
        var rows = navidrome.Where((_, i) => present[i]).Select(v =>
            InstanceSettingsHarness.Def(v.Key).IsSecret
                ? new MusicHoarder.Api.Persistence.InstanceSetting { Key = v.Key, SecretValue = v.Value }
                : new MusicHoarder.Api.Persistence.InstanceSetting { Key = v.Key, Value = v.Value });
        using var h = InstanceSettingsHarness.Create(storedRows: rows);

        await h.Store.LoadAsync();

        AssertNoReaderThrows(h);
        Assert.Equal(present.Any(p => p) && !present.All(p => p), h.Store.Current.Problems.Count == 1);
    }

    [Theory]
    [MemberData(nameof(NavidromeSubsets))]
    public async Task The_validator_agrees_with_the_real_pipeline_on_every_navidrome_subset(bool url, bool user, bool password)
    {
        var navidrome = InstanceSettingsHarness.ValidGroupOf(InstanceSettingsHarness.Def("Navidrome:BaseUrl"));
        var present = new[] { url, user, password };
        var environment = navidrome.Where((_, i) => present[i]).ToDictionary(v => v.Key, v => v.Value);
        using var h = InstanceSettingsHarness.Create(environment);
        await h.Store.LoadAsync();

        var validatorSaysInvalid = h.Validator.Check(h.Store.Current).Any(f => f.OptionsType == typeof(NavidromeOptions));
        var pipelineThrows = false;
        try
        {
            _ = h.Options<NavidromeOptions>();
        }
        catch (OptionsValidationException)
        {
            pipelineThrows = true;
        }

        Assert.Equal(pipelineThrows, validatorSaysInvalid);
        Assert.Equal(present.Any(p => p) && !present.All(p => p), pipelineThrows);
    }

    [Fact]
    public async Task A_stored_url_that_is_not_a_url_is_caught_by_the_same_validator_the_pipeline_uses()
    {
        using var h = InstanceSettingsHarness.Create(
            new Dictionary<string, string?>
            {
                ["Navidrome:BaseUrl"] = "not a url",
                ["Navidrome:Username"] = "admin",
                ["Navidrome:Password"] = "pw",
            });
        await h.Store.LoadAsync();

        Assert.Contains(h.Validator.Check(h.Store.Current), f => f.OptionsType == typeof(NavidromeOptions));
        Assert.Throws<OptionsValidationException>(() => h.Options<NavidromeOptions>());
    }
}
