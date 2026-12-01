using Sessions.Domain.Models;

namespace Sessions.Domain.Calculations;

/// <summary>Problems a re-ask can fix: impossible numbers, splits out of order, resistance gear missing or misusing its measures.</summary>
public static class TimedSwimValidator
{
    /// <summary>The strokes and modes a timed swim can be logged with: fewer than a session's, which uses the same enums.</summary>
    private static readonly Stroke[] Strokes = [Stroke.Free, Stroke.Back, Stroke.Breast, Stroke.Fly, Stroke.Im];
    private static readonly SwimMode[] Modes = [SwimMode.Swim, SwimMode.Kick, SwimMode.Pull];

    /// <summary>Both are required, so a swim is never filed under a default. The parameters are nullable to tell "left out" apart.</summary>
    public static List<string> ValidateStrokeAndMode(Stroke? stroke, SwimMode? mode)
    {
        var errors = new List<string>();
        if (stroke is not { } s || !Strokes.Contains(s)) errors.Add($"stroke is required and must be one of {string.Join(", ", Strokes)}");
        if (mode is not { } m || !Modes.Contains(m)) errors.Add($"mode is required and must be one of {string.Join(", ", Modes)}");
        return errors;
    }

    public static List<string> Validate(decimal dist, double seconds, IReadOnlyList<ResistanceItem> resistances, IReadOnlyList<Split> splits, int? intensity = null, double? strokeRate = null)
    {
        var errors = new List<string>();
        if (dist < 1) errors.Add("dist must be >= 1");
        if (decimal.Round(dist, 2) != dist) errors.Add("dist can have at most 2 decimal places");
        if (seconds <= 0) errors.Add("seconds must be > 0");
        if (intensity is < Intensity.Min or > Intensity.Max) errors.Add($"intensity must be between {Intensity.Min} and {Intensity.Max}");
        if (strokeRate <= 0) errors.Add("strokeRateCyclesPerMinute must be > 0");
        errors.AddRange(ResistanceCatalog.Validate(resistances));

        var lastDistance = 0m;
        var lastSeconds = 0.0;
        for (var i = 0; i < splits.Count; i++)
        {
            var split = splits[i];
            var path = $"splits[{i}]";

            if (split.DistanceFromStart <= lastDistance)
            {
                errors.Add($"{path}: distanceFromStart must increase from the previous split");
            }

            if (decimal.Round(split.DistanceFromStart, 2) != split.DistanceFromStart)
            {
                errors.Add($"{path}: distanceFromStart can have at most 2 decimal places");
            }

            if (split.DistanceFromStart >= dist)
            {
                errors.Add($"{path}: distanceFromStart must be less than dist ({dist}) - the finish time is the swim's own seconds, not a split");
            }

            if (split.Seconds <= lastSeconds)
            {
                errors.Add($"{path}: seconds must increase from the previous split");
            }

            if (split.Seconds >= seconds)
            {
                errors.Add($"{path}: seconds must be less than the swim's total seconds");
            }

            if (split.StrokeRateCyclesPerMinute is { } rate && rate <= 0)
            {
                errors.Add($"{path}: strokeRateCyclesPerMinute must be > 0");
            }

            lastDistance = split.DistanceFromStart;
            lastSeconds = split.Seconds;
        }

        return errors;
    }
}
