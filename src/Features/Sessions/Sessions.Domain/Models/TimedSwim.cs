namespace Sessions.Domain.Models;

public enum StartType { Push, Dive }

public enum FinishReference { Hand, Head, Feet }

/// <summary>A checkpoint before the finish: how far in, how long it took to get there, and the stroke rate at that point.</summary>
public sealed record Split
{
    public decimal DistanceFromStart { get; init; }

    public double Seconds { get; init; }

    /// <summary>Cycles/min, not individual arm strokes: one cycle is a full stroke cycle (e.g. two pulls for free/back).</summary>
    public int? StrokeRateCyclesPerMinute { get; init; }
}

/// <summary>
/// How one swim went: a time for a distance+stroke, logged like a gym set rather than as training volume. Usually swum during a
/// session (<see cref="SessionId"/> set, as a plain reference); sometimes standalone, e.g. a race result. The "event" is just
/// <see cref="Dist"/> + <see cref="Stroke"/> (e.g. "50 Free") - no separate meet/event field. Timed swims have their own metrics
/// and never feed the session volume metrics.
/// </summary>
public class TimedSwim
{
    /// <summary>What a swim logged without a start counts as.</summary>
    public const StartType DefaultStartType = StartType.Dive;

    /// <summary>What a swim logged without a finish counts as.</summary>
    public const FinishReference DefaultFinish = FinishReference.Hand;

    public Guid Id { get; set; }

    public Guid OwnerId { get; set; }

    /// <summary>Null when logged standalone (e.g. a race result with no training session behind it).</summary>
    public Guid? SessionId { get; set; }

    public DateOnly PerformedOn { get; set; }

    public PoolCourse Course { get; set; }

    public decimal Dist { get; set; }

    public Stroke Stroke { get; set; }

    public SwimMode Mode { get; set; } = SwimMode.Swim;

    /// <summary>The swim's total time. Always required - splits are optional detail on top of it, not a substitute for it.</summary>
    public double Seconds { get; set; }

    /// <summary>The effort as a percent of maximum (1-100), as the client sent it; null means unspecified.</summary>
    public int? Intensity { get; set; }

    public StartType StartType { get; set; } = DefaultStartType;

    public FinishReference Finish { get; set; } = DefaultFinish;

    /// <summary>The gear the swim was done with (sponges, parachute, ...); empty when unresisted. Replaced as a whole on edit.</summary>
    public List<TimedSwimResistance> Resistances { get; set; } = [];

    /// <summary>A serialized <see cref="Split"/> list ("[]" when there are none). Kept as JSON rather than a child table: read as a
    /// whole with the swim, never queried at the SQL level.</summary>
    public string SplitsJson { get; set; } = "[]";

    /// <summary>The whole swim's stroke rate in cycles/min, as the client sent it; never derived from the splits. Null means unspecified.</summary>
    public double? StrokeRateCyclesPerMinute { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>When the swim was deleted; null while it is not. A deleted swim is left out of every ordinary read and can be restored.</summary>
    public DateTimeOffset? DeletedAt { get; set; }

    /// <summary>Where a swim logged by a repeatable request came from, unique per owner, so running that request again adds nothing.</summary>
    public string? SourceKey { get; set; }

    public DistanceUnit Unit => Course == PoolCourse.Scy ? DistanceUnit.Yards : DistanceUnit.Metres;
}
