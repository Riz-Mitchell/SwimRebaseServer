using System.Text.Json;
using Sessions.Application.Tools;
using Sessions.Domain.Calculations;
using Sessions.Domain.Models;

namespace SwimRebase.Tests.Sessions;

public class EffortMappingsToolTests
{
    [Fact]
    public void Each_custom_band_defaults_to_the_top_of_its_range()
    {
        var json = EffortMappingsTool.Format([], [new EffortBand("easy", "Easy", 1, 69), new EffortBand("threshold", "Threshold", 70, 85)]);

        var bands = JsonDocument.Parse(json).RootElement.GetProperty("customScale").EnumerateArray().ToList();
        Assert.Equal([69, 85], bands.Select(b => b.GetProperty("defaultPercent").GetInt32()));
        Assert.Equal((70, 85), (bands[1].GetProperty("min").GetInt32(), bands[1].GetProperty("max").GetInt32()));
    }

    [Fact]
    public void Saved_terms_are_unchanged_and_no_scale_is_sent_when_the_user_has_none()
    {
        var json = EffortMappingsTool.Format([new UserEffortTerm { Phrase = "submax", Percent = 90 }], null);

        var root = JsonDocument.Parse(json).RootElement;
        Assert.Equal(90, Assert.Single(root.GetProperty("savedTerms").EnumerateArray().ToList()).GetProperty("percent").GetInt32());
        Assert.False(root.TryGetProperty("customScale", out _));
    }

    [Fact]
    public void The_description_tells_the_model_to_use_the_default_unless_the_user_says_otherwise()
    {
        Assert.Contains("defaultPercent", EffortMappingsTool.Description);
        Assert.DoesNotContain("ask which percent in that range", EffortMappingsTool.Description);
    }
}
