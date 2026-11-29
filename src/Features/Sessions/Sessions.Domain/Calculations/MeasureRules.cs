namespace Sessions.Domain.Calculations;

/// <summary>The rules every stored gear measurement shares, matching its numeric(8,2) column.</summary>
public static class MeasureRules
{
    public const decimal Max = 999999.99m;

    /// <summary>What is wrong with <paramref name="value"/> as a measurement called <paramref name="name"/>; null when nothing is.</summary>
    public static string? Problem(string name, decimal value) => value switch
    {
        <= 0 => $"{name} must be > 0",
        > Max => $"{name} can be at most {Max}",
        _ when decimal.Round(value, 2) != value => $"{name} can have at most 2 decimal places",
        _ => null,
    };
}
