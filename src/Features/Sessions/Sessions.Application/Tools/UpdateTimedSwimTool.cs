using System.Globalization;
using Sessions.Application.Services;
using Sessions.Domain.Models;

namespace Sessions.Application.Tools;

/// <summary>The wire form of "change this timed swim": an id and only the fields to change.</summary>
public static class UpdateTimedSwimTool
{
    public const string Name = "update_timed_swim";

    /// <summary>How long after being logged a swim can still be changed without approval in auto-save mode.</summary>
    public static readonly TimeSpan AutoSaveWindow = TimeSpan.FromHours(12);

    private const string ClearIntensity = "intensity";
    private const string ClearStrokeRate = "strokeRateCyclesPerMinute";

    public const string Description =
        "Changes one timed swim the user has already logged, such as correcting a misheard time. Send its id (from an earlier result or find_timed_swims) " +
        "and only the fields to change; everything left out is kept. Never fill in other fields, from a <practice_defaults> block or anything else. " +
        "To remove the intensity or the stroke rate, name it in clear. resistances and splits, when sent, replace the whole list (send [] to empty it). " +
        "Changing the course keeps the numbers as they are; it does not convert distances. The values are written as for create_timed_swims: " +
        "intensity only from the user or their saved wording, and strokeRateCyclesPerMinute in full stroke cycles. If it is not clear which swim the " +
        "user means, ask. Depending on the chat's mode the change is made at once or after the user approves it. The result gives the swim before and " +
        "after: say what changed in one short sentence. To undo a change, call this again with the values from before.";

    public const string Schema = """
        {"type":"object","properties":{
        "id":{"type":"string","description":"the swim's id"},
        "performedOn":{"type":"string","description":"yyyy-MM-dd"},
        "course":{"type":"string","enum":["scy","scm","lcm"]},
        "dist":{"type":"number"},
        "stroke":{"type":"string","enum":["free","back","breast","fly","im"]},
        "mode":{"type":"string","enum":["swim","kick","pull"]},
        "seconds":{"type":"number"},
        "intensity":{"type":"integer","description":"1-100"},
        "startType":{"type":"string","enum":["push","dive"]},
        "finish":{"type":"string","enum":["hand","head","feet"]},
        "resistances":{"type":"array","items":{"type":"object","properties":{"kind":{"type":"string","enum":["sponges","parachute","dragSuit","powerTower"]},"count":{"type":"integer"},"widthCm":{"type":"number"},"heightCm":{"type":"number"},"weight":{"type":"number"},"weightUnit":{"type":"string","enum":["kg","lbs"]}},"required":["kind"]}},
        "splits":{"type":"array","items":{"type":"object","properties":{"distanceFromStart":{"type":"number"},"seconds":{"type":"number"},"strokeRateCyclesPerMinute":{"type":"integer"}},"required":["distanceFromStart","seconds"]}},
        "strokeRateCyclesPerMinute":{"type":"number"},
        "clear":{"type":"array","items":{"type":"string","enum":["intensity","strokeRateCyclesPerMinute"]}}
        },"required":["id"]}
        """;

    /// <exception cref="InvalidTimedSwimException">The input cannot be read, has no id, or names an unknown value.</exception>
    public static (Guid Id, TimedSwimPatch Patch) Parse(string inputJson)
    {
        var input = TimedSwimToolInput.Read<Input>(inputJson);
        var problems = new List<string>();
        if (input.Id is not { } id || id == Guid.Empty) problems.Add("id is required - get it from find_timed_swims");
        if (input.PerformedOn == default(DateOnly) && input.PerformedOn is not null) problems.Add("performedOn must be a real date");
        if (input.Course is { } course && !Enum.IsDefined(course)) problems.Add("course must be one of scy, scm, lcm");
        if (input.StartType is { } start && !Enum.IsDefined(start)) problems.Add("startType must be push or dive");
        if (input.Finish is { } finish && !Enum.IsDefined(finish)) problems.Add("finish must be hand, head or feet");
        if (input.Resistances?.Any(r => r is null) == true || input.Splits?.Any(s => s is null) == true) problems.Add("resistances and splits cannot contain empty entries");
        var clear = input.Clear ?? [];
        if (clear.Any(c => c is not (ClearIntensity or ClearStrokeRate))) problems.Add($"clear can only name {ClearIntensity} and {ClearStrokeRate}");
        if (problems.Count > 0)
        {
            throw new InvalidTimedSwimException(problems);
        }

        return (input.Id!.Value, new TimedSwimPatch(
            input.PerformedOn, input.Course, input.Dist, input.Stroke, input.Mode, input.Seconds, input.Intensity, input.StartType, input.Finish,
            input.Resistances?.Select(r => r!).ToList(), input.Splits?.Select(s => s!).ToList(), input.StrokeRateCyclesPerMinute,
            clear.Contains(ClearIntensity), clear.Contains(ClearStrokeRate)));
    }

    /// <summary>The swim as it is, then each change asked for.</summary>
    public static string Preview(TimedSwimView swim, TimedSwimPatch patch)
    {
        var changes = new List<string>();
        void Add(string field, object? value)
        {
            if (value is not null) changes.Add(string.Create(CultureInfo.InvariantCulture, $"{field}: {value}"));
        }

        Add("date", patch.PerformedOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        Add("course", patch.Course?.ToString().ToUpperInvariant());
        Add("distance", patch.Dist);
        Add("stroke", patch.Stroke);
        Add("mode", patch.Mode);
        Add("seconds", patch.Seconds);
        Add("intensity", patch.ClearIntensity ? "removed" : patch.Intensity);
        Add("start", patch.StartType);
        Add("finish", patch.Finish);
        Add("resistances", patch.Resistances is { } gear ? gear.Count == 0 ? "removed" : string.Join(", ", gear.Select(r => r.Kind)) : null);
        Add("splits", patch.Splits is { } splits ? $"replaced with {splits.Count}" : null);
        Add("stroke rate", patch.ClearStrokeRate ? "removed" : patch.StrokeRateCyclesPerMinute);

        return $"{CreateTimedSwimsTool.Line(swim)}\nChange to - {string.Join("; ", changes)}";
    }

    public static string Format(TimedSwimView before, TimedSwimView after) =>
        SessionJson.Serialize(new { before = CreateTimedSwimsTool.Summary(before), after = CreateTimedSwimsTool.Summary(after) });

    private sealed record Input(
        Guid? Id,
        DateOnly? PerformedOn,
        PoolCourse? Course,
        decimal? Dist,
        Stroke? Stroke,
        SwimMode? Mode,
        double? Seconds,
        int? Intensity,
        StartType? StartType,
        FinishReference? Finish,
        List<ResistanceItem?>? Resistances,
        List<SplitDto?>? Splits,
        double? StrokeRateCyclesPerMinute,
        List<string?>? Clear);
}
