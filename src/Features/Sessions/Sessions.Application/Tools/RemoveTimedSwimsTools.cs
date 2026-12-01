using Sessions.Application.Services;
using Sessions.Domain.Models;

namespace Sessions.Application.Tools;

/// <summary>The wire form of "delete these timed swims" and "bring these back": both take only ids.</summary>
public static class TimedSwimIdsInput
{
    public const string Schema = """
        {"type":"object","properties":{"ids":{"type":"array","minItems":1,"maxItems":50,"items":{"type":"string"}}},"required":["ids"]}
        """;

    /// <returns>The distinct ids, possibly none; <see cref="TimedSwimService"/> checks how many there are.</returns>
    /// <exception cref="InvalidTimedSwimException">The input cannot be read.</exception>
    public static IReadOnlyList<Guid> Parse(string inputJson) =>
        (TimedSwimToolInput.Read<Input>(inputJson).Ids ?? []).Distinct().ToList();

    /// <summary>The swims a call would act on, one line each, under <paramref name="heading"/>.</summary>
    public static string Preview(string heading, IReadOnlyList<TimedSwimView> swims) =>
        $"{heading}\n{string.Join('\n', swims.Select((s, i) => $"{i + 1}. {CreateTimedSwimsTool.Line(s)}"))}";

    private sealed record Input(List<Guid>? Ids);
}

public static class DeleteTimedSwimsTool
{
    public const string Name = "delete_timed_swims";

    public const string Description =
        "Deletes timed swims the user no longer wants, such as one logged by mistake. Send all their ids in one call (from an earlier result or " +
        "find_timed_swims). Only delete when the user clearly asks to remove a swim; to correct one use update_timed_swim. If it is not clear which swims " +
        "they mean, ask. Deleted swims can be brought back with restore_timed_swims. Depending on the chat's mode they are deleted at once or after the " +
        "user approves. Say what was deleted in one short sentence.";

    public static string Format(IReadOnlyList<TimedSwimView> deleted) =>
        SessionJson.Serialize(new { deleted = deleted.Count, swims = deleted.Select(CreateTimedSwimsTool.Summary).ToList() });
}

public static class RestoreTimedSwimsTool
{
    public const string Name = "restore_timed_swims";

    public const string Description =
        "Brings back deleted timed swims, for example to undo a deletion. Send all their ids in one call (from the delete result, or find_timed_swims " +
        "with deleted set to true). Depending on the chat's mode they are restored at once or after the user approves. Say what was restored in one " +
        "short sentence.";

    public static string Format(IReadOnlyList<TimedSwimView> restored) =>
        SessionJson.Serialize(new { restored = restored.Count, swims = restored.Select(CreateTimedSwimsTool.Summary).ToList() });
}
