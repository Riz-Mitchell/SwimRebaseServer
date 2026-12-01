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
        "named effort bands, each covering min to max percent: if their word names a band that covers more than one percent, ask which percent in that range. " +
        "If their word is in neither, ask what percent they mean, or leave intensity out if they would rather not say. Never estimate a percent.";

    public const string Schema = """
        {"type":"object","properties":{}}
        """;

    public static string Format(IReadOnlyList<UserEffortTerm> terms, IReadOnlyList<EffortBand>? customScale) =>
        SessionJson.Serialize(new { savedTerms = terms.Select(t => new { t.Phrase, t.Percent }).ToList(), customScale });
}
