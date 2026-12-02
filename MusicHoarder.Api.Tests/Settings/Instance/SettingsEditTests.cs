using MusicHoarder.Api.Settings.Instance;

namespace MusicHoarder.Api.Tests.Settings.Instance;

public class SettingsEditTests
{
    private static bool Parse(Dictionary<string, string?> wire, out SettingsEdit? edit, out IReadOnlyList<SettingError> errors) =>
        SettingsEdit.TryParse(wire, out edit, out errors);

    [Fact]
    public void Absent_keys_are_untouched_null_and_blank_clear_text_is_trimmed_and_set()
    {
        var ok = Parse(new()
        {
            ["QualityGrading:Model"] = "  my/model  ",
            ["QualityGrading:ApiKey"] = null,
            ["Navidrome:Username"] = "   ",
        }, out var edit, out _);

        Assert.True(ok);
        Assert.Equal(3, edit!.Edits.Count);
        Assert.Equal("my/model", edit.Edits[InstanceSettingsHarness.Def("QualityGrading:Model")].Value);
        Assert.True(edit.Edits[InstanceSettingsHarness.Def("QualityGrading:ApiKey")].IsClear);
        Assert.True(edit.Edits[InstanceSettingsHarness.Def("Navidrome:Username")].IsClear);
        Assert.DoesNotContain(InstanceSettingsHarness.Def("Navidrome:Password"), edit.Edits.Keys);
    }

    [Theory]
    [InlineData("Not:AKey", "x")]
    [InlineData("QualityGrading:Model", "line\nbreak")]
    [InlineData("QualityGrading:ApiKey", "tab\there")]
    [InlineData("QualityGrading:BaseUrl", "not a url")]
    [InlineData("QualityGrading:BaseUrl", "/relative/path")]
    [InlineData("QualityGrading:BaseUrl", "ftp://example.test/")]
    [InlineData("Resend:FromAddress", "no-at-sign")]
    [InlineData("Resend:FromAddress", "@")]
    [InlineData("Resend:FromAddress", "noreply@musichoarder.local")]
    [InlineData("Resend:FromAddress", "auth@localhost")]
    [InlineData("Resend:FromAddress", "auth@.example.com")]
    [InlineData("Resend:FromAddress", "auth@example..com")]
    public void A_bad_value_is_refused_and_the_error_names_the_key_not_the_value(string key, string value)
    {
        var ok = Parse(new() { [key] = value }, out var edit, out var errors);

        Assert.False(ok);
        Assert.Null(edit);
        var error = Assert.Single(errors);
        Assert.Equal(key, error.Key);
        Assert.DoesNotContain(value.Trim(), error.Message);
    }

    [Fact]
    public void A_value_over_the_length_cap_is_refused()
    {
        Assert.False(Parse(new() { ["QualityGrading:Model"] = new string('a', SettingsEdit.MaxValueLength + 1) }, out _, out _));
        Assert.True(Parse(new() { ["QualityGrading:Model"] = new string('a', SettingsEdit.MaxValueLength) }, out _, out _));
    }

    [Theory]
    [InlineData("auth@example.com")]
    [InlineData("MusicHoarder <auth@example.test>")]
    public void A_verified_domain_sender_or_display_name_is_accepted(string value) =>
        Assert.True(Parse(new() { ["Resend:FromAddress"] = value }, out _, out _));

    [Fact]
    public void One_bad_value_refuses_the_whole_body()
    {
        var ok = Parse(new() { ["QualityGrading:Model"] = "fine", ["QualityGrading:BaseUrl"] = "nope" }, out var edit, out var errors);

        Assert.False(ok);
        Assert.Null(edit);
        Assert.Equal("QualityGrading:BaseUrl", Assert.Single(errors).Key);
    }
}
