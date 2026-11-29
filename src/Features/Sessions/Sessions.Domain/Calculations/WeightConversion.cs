using Sessions.Domain.Models;

namespace Sessions.Domain.Calculations;

/// <summary>Brings weights entered in either unit to kilograms.</summary>
public static class WeightConversion
{
    public const decimal KgPerPound = 0.45359237m;

    /// <returns>Kilograms to 2 decimal places, or null when either the weight or its unit is missing.</returns>
    public static decimal? ToKg(decimal? weight, WeightUnit? unit) => (weight, unit) switch
    {
        ({ } value, WeightUnit.Kg) => value,
        ({ } value, WeightUnit.Lbs) => Math.Round(value * KgPerPound, 2, MidpointRounding.AwayFromZero),
        _ => null,
    };
}
