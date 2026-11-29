namespace Sessions.Domain.Models;

/// <summary>The kinds of resistance gear a swim can be done with. Each kind's measures are defined in <see cref="Calculations.ResistanceCatalog"/>.</summary>
public enum ResistanceKind { Sponges, Parachute, DragSuit, PowerTower }

/// <summary>The unit a swimmer entered a weight in.</summary>
public enum WeightUnit { Kg, Lbs }

/// <summary>
/// One piece of resistance gear as it goes over the wire and back: a kind plus the measures that kind uses (sponge count, parachute
/// width and height, power tower weight). Dimensions are in centimetres; a weight is kept in the unit it was entered in. Which measures a
/// kind allows or requires is checked
/// by <see cref="Calculations.ResistanceCatalog.Validate"/>.
/// </summary>
public sealed record ResistanceItem
{
    public ResistanceKind Kind { get; init; }

    public int? Count { get; init; }

    public decimal? WidthCm { get; init; }

    public decimal? HeightCm { get; init; }

    public decimal? Weight { get; init; }

    public WeightUnit? WeightUnit { get; init; }

    /// <summary>The weight in kilograms, so weights entered in either unit compare; null without both a weight and its unit.</summary>
    public decimal? WeightKg => Calculations.WeightConversion.ToKg(Weight, WeightUnit);

    /// <summary>A parachute's area, derived from its width and height; null for anything without both.</summary>
    public decimal? AreaCm2 => WidthCm is { } w && HeightCm is { } h ? w * h : null;

    public static ResistanceItem Of(TimedSwimResistance r) => new()
    {
        Kind = r.Kind, Count = r.Count, WidthCm = r.WidthCm, HeightCm = r.HeightCm, Weight = r.Weight, WeightUnit = r.WeightUnit,
    };
}

/// <summary>The stored form of a <see cref="ResistanceItem"/>: a child row of a <see cref="TimedSwim"/>, so metrics can filter and group by kind in SQL.</summary>
public class TimedSwimResistance
{
    public Guid Id { get; set; }

    public Guid TimedSwimId { get; set; }

    public ResistanceKind Kind { get; set; }

    public int? Count { get; set; }

    public decimal? WidthCm { get; set; }

    public decimal? HeightCm { get; set; }

    public decimal? Weight { get; set; }

    public WeightUnit? WeightUnit { get; set; }

    public static TimedSwimResistance From(Guid timedSwimId, ResistanceItem item) => new()
    {
        Id = Guid.NewGuid(), TimedSwimId = timedSwimId, Kind = item.Kind, Count = item.Count, WidthCm = item.WidthCm,
        HeightCm = item.HeightCm, Weight = item.Weight, WeightUnit = item.WeightUnit,
    };
}
