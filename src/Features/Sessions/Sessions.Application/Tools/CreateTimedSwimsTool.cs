using System.Globalization;
using System.Text;
using System.Text.Json;
using Sessions.Application.Services;
using Sessions.Domain.Models;

namespace Sessions.Application.Tools;

/// <summary>
/// The wire form of "log these timed swims" - what the chat's model sends - how it is read, shown for approval and written back.
/// Transport-neutral, like <see cref="Metrics.MetricsTool"/>. A swim logged this way is always standalone: the form has no session id.
/// </summary>
public static class CreateTimedSwimsTool
{
    public const string Name = "create_timed_swims";

    public const string Description =
        "Saves one or more timed swims (a time for a distance and stroke) to the user's log. Each timed rep is its own entry; all are saved or none. " +
        "For timed results only, not for logging training volume or a workout board. Every swim needs performedOn, course, dist, stroke, mode and seconds. " +
        "The user's message may include a <practice_defaults> block (today's date, pool course, stroke, effort wording, stroke rate unit). " +
        "Use it only for details the user did not say; what the user says always wins, and the newest block replaces earlier ones. " +
        "Its Today is the date of a swim with no date said, and what words such as yesterday count from. " +
        "Ask for anything neither the user nor the block has made clear, including the date (without a block, never assume today's) and the pool course. " +
        "A stroke named without kick or pull is mode swim. seconds is the whole time in seconds (1:02.50 is 62.5). " +
        "intensity is the percent of maximum effort: use a percent the user gave, else the block's Effort entry for their word, else one from get_effort_mappings; " +
        "otherwise leave it out and never estimate it. " +
        "strokeRateCyclesPerMinute counts full stroke cycles: if the block says the user gives individual arm strokes, halve the rate for free and back, " +
        "keep it for fly and breast, and ask for im. " +
        "Leave startType and finish out unless the user said them (they default to dive and hand). " +
        "resistances lists gear used, each kind once: sponges needs count; parachute needs widthCm and heightCm (ask, as saved parachute sizes cannot be read here); " +
        "dragSuit takes nothing else; powerTower needs weight and weightUnit. Swims are not linked to a training session. " +
        "Depending on the chat's mode the swims are saved at once or after the user approves them. Once the result confirms they are saved, say back what " +
        "was saved in one short sentence, so a mistake can be noticed. To correct a swim that is already saved use update_timed_swim: never log it again.";

    public const string Schema = """
        {"type":"object","properties":{"swims":{"type":"array","minItems":1,"maxItems":50,"items":{"type":"object","properties":{
        "performedOn":{"type":"string","description":"date swum, yyyy-MM-dd"},
        "course":{"type":"string","enum":["scy","scm","lcm"]},
        "dist":{"type":"number","description":"in the course's unit: yards for scy, otherwise metres"},
        "stroke":{"type":"string","enum":["free","back","breast","fly","im"]},
        "mode":{"type":"string","enum":["swim","kick","pull"]},
        "seconds":{"type":"number"},
        "intensity":{"type":"integer","description":"1-100"},
        "startType":{"type":"string","enum":["push","dive"]},
        "finish":{"type":"string","enum":["hand","head","feet"]},
        "resistances":{"type":"array","items":{"type":"object","properties":{"kind":{"type":"string","enum":["sponges","parachute","dragSuit","powerTower"]},"count":{"type":"integer"},"widthCm":{"type":"number"},"heightCm":{"type":"number"},"weight":{"type":"number"},"weightUnit":{"type":"string","enum":["kg","lbs"]}},"required":["kind"]}},
        "splits":{"type":"array","description":"checkpoints before the finish; times are from the start","items":{"type":"object","properties":{"distanceFromStart":{"type":"number"},"seconds":{"type":"number"},"strokeRateCyclesPerMinute":{"type":"integer"}},"required":["distanceFromStart","seconds"]}},
        "strokeRateCyclesPerMinute":{"type":"number","description":"for the whole swim, in full stroke cycles"}
        },"required":["performedOn","course","dist","stroke","mode","seconds"]}}},"required":["swims"]}
        """;

    /// <summary>
    /// Reads the model's input. The date and course are checked here because the request type cannot say "left out": they would
    /// silently become the first date and course. Everything else is left to <see cref="TimedSwimService"/>.
    /// </summary>
    /// <exception cref="InvalidTimedSwimException">The input cannot be read, or a swim is missing its date or course.</exception>
    public static IReadOnlyList<LogTimedSwimRequest> Parse(string inputJson)
    {
        Input input;
        try
        {
            input = SessionJson.Deserialize<Input>(string.IsNullOrWhiteSpace(inputJson) ? "{}" : inputJson);
        }
        catch (JsonException ex)
        {
            throw new InvalidTimedSwimException([$"could not read the swims: {ex.Message}"]);
        }

        var problems = new List<string>();
        var requests = new List<LogTimedSwimRequest>();
        var swims = input.Swims ?? [];
        for (var i = 0; i < swims.Count; i++)
        {
            var path = $"swims[{i}]";
            if (swims[i] is not { } swim)
            {
                problems.Add($"{path}: is empty");
                continue;
            }

            var before = problems.Count;
            if (swim.PerformedOn is not { } performedOn || performedOn == default) problems.Add($"{path}: performedOn is required - use Today from practice_defaults if the message has it, otherwise ask the user which date they swam");
            if (swim.Course is not { } course || !Enum.IsDefined(course)) problems.Add($"{path}: course is required and must be one of scy, scm, lcm");
            if (swim.StartType is { } start && !Enum.IsDefined(start)) problems.Add($"{path}: startType must be push or dive");
            if (swim.Finish is { } finish && !Enum.IsDefined(finish)) problems.Add($"{path}: finish must be hand, head or feet");
            if (swim.Resistances?.Any(r => r is null) == true || swim.Splits?.Any(s => s is null) == true) problems.Add($"{path}: resistances and splits cannot contain empty entries");
            if (problems.Count == before)
            {
                requests.Add(new LogTimedSwimRequest(
                    SessionId: null, swim.PerformedOn!.Value, swim.Course!.Value, swim.Dist, swim.Stroke, swim.Mode, swim.Seconds, swim.Intensity,
                    swim.StartType, swim.Finish, swim.Resistances?.Select(r => r!).ToList(), swim.Splits?.Select(s => s!).ToList(), swim.StrokeRateCyclesPerMinute));
            }
        }

        return problems.Count > 0 ? throw new InvalidTimedSwimException(problems) : requests;
    }

    /// <summary>What approving would save, one line per swim, with the start and finish defaults filled in.</summary>
    public static string Preview(IReadOnlyList<LogTimedSwimRequest> swims)
    {
        var text = new StringBuilder();
        for (var i = 0; i < swims.Count; i++)
        {
            text.Append(i + 1).Append(". ").Append(Line(swims[i])).Append('\n');
        }

        return text.ToString().TrimEnd();
    }

    /// <summary>One swim as a person reads it on an approval card.</summary>
    internal static string Line(LogTimedSwimRequest s)
    {
        var unit = s.Course == PoolCourse.Scy ? "yd" : "m";
        List<string> parts =
        [
            s.PerformedOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            s.Course.ToString().ToUpperInvariant(),
            string.Create(CultureInfo.InvariantCulture, $"{s.Dist}{unit} {s.Stroke} {s.Mode}"),
            string.Create(CultureInfo.InvariantCulture, $"{s.Seconds} s"),
            s.Intensity is { } intensity ? $"intensity {intensity}%" : "no intensity",
            $"{s.StartType ?? TimedSwim.DefaultStartType} start, {s.Finish ?? TimedSwim.DefaultFinish} finish",
        ];
        parts.AddRange((s.Resistances ?? []).Select(Describe));
        if (s.StrokeRateCyclesPerMinute is { } rate) parts.Add(string.Create(CultureInfo.InvariantCulture, $"{rate} cycles/min"));
        parts.AddRange((s.Splits ?? []).Select(split => string.Create(CultureInfo.InvariantCulture,
            $"split {split.DistanceFromStart}{unit} at {split.Seconds} s{(split.StrokeRateCyclesPerMinute is { } r ? $" ({r} cycles/min)" : "")}")));

        return string.Join(" | ", parts);
    }

    internal static string Line(TimedSwimView v) => Line(new LogTimedSwimRequest(
        v.SessionId, v.PerformedOn, v.Course, v.Dist, v.Stroke, v.Mode, v.Seconds, v.Intensity, v.StartType, v.Finish, [.. v.Resistances],
        v.Splits.Select(s => new SplitDto(s.DistanceFromStart, s.Seconds, s.StrokeRateCyclesPerMinute)).ToList(), v.StrokeRateCyclesPerMinute));

    public static string Format(IReadOnlyList<TimedSwimView> saved) => SessionJson.Serialize(new
    {
        saved = saved.Count,
        swims = saved.Select(Summary).ToList(),
    });

    /// <summary>A swim as the model is told about it: everything it would need to describe it, change it or put it back.</summary>
    internal static object Summary(TimedSwimView v) => new
    {
        v.Id, v.PerformedOn, v.Course, v.Dist, v.Stroke, v.Mode, v.Seconds, v.Intensity, v.StartType, v.Finish,
        v.StrokeRateCyclesPerMinute, v.Resistances, v.Splits, LoggedAt = v.CreatedAt,
    };

    /// <summary>A short name for one saved swim, e.g. "25m Fly - 11.84 s".</summary>
    public static string Label(TimedSwimView v) =>
        string.Create(CultureInfo.InvariantCulture, $"{v.Dist}{(v.Unit == DistanceUnit.Yards ? "yd" : "m")} {v.Stroke}{(v.Mode == SwimMode.Swim ? "" : $" {v.Mode}")} - {v.Seconds} s");

    private static string Describe(ResistanceItem r) => r.Kind switch
    {
        ResistanceKind.Sponges => $"Sponges x{r.Count}",
        ResistanceKind.Parachute => string.Create(CultureInfo.InvariantCulture, $"Parachute {r.WidthCm}x{r.HeightCm} cm"),
        ResistanceKind.PowerTower => string.Create(CultureInfo.InvariantCulture, $"PowerTower {r.Weight} {r.WeightUnit}"),
        _ => r.Kind.ToString(),
    };

    private sealed record Input(List<SwimInput?>? Swims);

    private sealed record SwimInput(
        DateOnly? PerformedOn,
        PoolCourse? Course,
        decimal Dist,
        Stroke? Stroke,
        SwimMode? Mode,
        double Seconds,
        int? Intensity,
        StartType? StartType,
        FinishReference? Finish,
        List<ResistanceItem?>? Resistances,
        List<SplitDto?>? Splits,
        double? StrokeRateCyclesPerMinute);
}
