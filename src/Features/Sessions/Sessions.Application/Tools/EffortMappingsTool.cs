using Sessions.Domain.Calculations;
using Sessions.Domain.Models;

namespace Sessions.Application.Tools;

/// <summary>The wire form of "what do this swimmer's effort words mean". Transport-neutral, like <see cref="Metrics.MetricsTool"/>.</summary>
public static class EffortMappingsTool
{
    public const string Name = "get_effort_mappings";

    public const string Description =
        "Reads what the user's own effort wording means, as a percent of maximum effort (1-100). Call it before create_timed_swims when the user describes effort " +
        "in words rather than as a percent, unless the Effort list in the message's <practice_defaults> block gives that word a percent: " +
        "then use that and do not call. savedTerms maps a phrase (ignore case) to one percent: use that percent. customScale, when present, is the user's own " +
        "named effort bands, each covering min to max percent: if their word names a band, use its defaultPercent (the top of the band) unless the user gives " +
        "a percent or says where in the band they were (such as the low end), and then use that. " +
        "If their word is in neither, ask what percent they mean, or leave intensity out if they would rather not say. Never estimate a percent.";

    public const string Schema = """
        {"type":"object","properties":{}}
        """;

    public static string Format(IReadOnlyList<UserEffortTerm> terms, IReadOnlyList<EffortBand>? customScale) =>
        SessionJson.Serialize(new
        {
            savedTerms = terms.Select(t => new { t.Phrase, t.Percent }).ToList(),
            customScale = customScale?.Select(b => new { b.Key, b.Label, b.Min, b.Max, defaultPercent = DefaultPercent(b) }).ToList(),
        });

    /// <summary>The percent a band's name means when the user says nothing more: the top of the band, so a named effort is never logged below it.</summary>
    public static int DefaultPercent(EffortBand band) => band.Max;
}
