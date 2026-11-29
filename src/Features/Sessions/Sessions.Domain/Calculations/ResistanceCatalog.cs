using Sessions.Domain.Models;

namespace Sessions.Domain.Calculations;

/// <summary>The measures a piece of resistance gear can carry.</summary>
[Flags]
public enum ResistanceMeasure
{
    None = 0,
    Count = 1,
    WidthCm = 2,
    HeightCm = 4,
    Weight = 8,
    WeightUnit = 16,
}

/// <summary>
/// What each <see cref="ResistanceKind"/> measures: which measures it must have and which it may have. Adding common gear is one
/// line here, so the rest of the pipeline (storage, validation, metrics) needs no change.
/// </summary>
public static class ResistanceCatalog
{
    public sealed record Spec(ResistanceMeasure Required, ResistanceMeasure Allowed);

    /// <summary>A kind that must have exactly <paramref name="measures"/>.</summary>
    private static Spec Exactly(ResistanceMeasure measures) => new(measures, measures);

    public static IReadOnlyDictionary<ResistanceKind, Spec> Specs { get; } = new Dictionary<ResistanceKind, Spec>
    {
        [ResistanceKind.Sponges] = Exactly(ResistanceMeasure.Count),
        [ResistanceKind.Parachute] = Exactly(ResistanceMeasure.WidthCm | ResistanceMeasure.HeightCm),
        [ResistanceKind.DragSuit] = Exactly(ResistanceMeasure.None),
        [ResistanceKind.PowerTower] = Exactly(ResistanceMeasure.Weight | ResistanceMeasure.WeightUnit),
    };

    /// <summary>Problems a re-ask can fix, one per issue, each naming the item it is about.</summary>
    public static List<string> Validate(IReadOnlyList<ResistanceItem> resistances)
    {
        var errors = new List<string>();
        var seen = new HashSet<ResistanceKind>();

        for (var i = 0; i < resistances.Count; i++)
        {
            var item = resistances[i];
            var path = $"resistances[{i}]";
            if (!Specs.TryGetValue(item.Kind, out var spec))
            {
                errors.Add($"{path}: unknown kind {item.Kind}");
                continue;
            }

            if (!seen.Add(item.Kind))
            {
                errors.Add($"{path}: {item.Kind} is listed more than once");
            }

            var present = Present(item);
            foreach (var missing in Names(spec.Required & ~present))
            {
                errors.Add($"{path}: {item.Kind} needs {missing}");
            }

            foreach (var extra in Names(present & ~spec.Allowed))
            {
                errors.Add($"{path}: {item.Kind} does not use {extra}");
            }

            if (item.Count is <= 0) errors.Add($"{path}: count must be > 0");
            CheckMeasure(errors, path, "widthCm", item.WidthCm);
            CheckMeasure(errors, path, "heightCm", item.HeightCm);
            CheckMeasure(errors, path, "weight", item.Weight);
            if (item.WeightUnit is { } unit && !Enum.IsDefined(unit)) errors.Add($"{path}: weightUnit must be one of {string.Join(", ", Enum.GetNames<WeightUnit>())}");
        }

        return errors;
    }

    private static void CheckMeasure(List<string> errors, string path, string name, decimal? value)
    {
        if (value is { } measure && MeasureRules.Problem(name, measure) is { } problem) errors.Add($"{path}: {problem}");
    }

    private static ResistanceMeasure Present(ResistanceItem item)
    {
        var present = ResistanceMeasure.None;
        if (item.Count is not null) present |= ResistanceMeasure.Count;
        if (item.WidthCm is not null) present |= ResistanceMeasure.WidthCm;
        if (item.HeightCm is not null) present |= ResistanceMeasure.HeightCm;
        if (item.Weight is not null) present |= ResistanceMeasure.Weight;
        if (item.WeightUnit is not null) present |= ResistanceMeasure.WeightUnit;
        return present;
    }

    private static IEnumerable<string> Names(ResistanceMeasure measures) =>
        Enum.GetValues<ResistanceMeasure>().Where(m => m != ResistanceMeasure.None && measures.HasFlag(m)).Select(m => char.ToLowerInvariant(m.ToString()[0]) + m.ToString()[1..]);
}
