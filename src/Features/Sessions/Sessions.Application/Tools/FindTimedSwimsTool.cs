using System.Text.Json;
using Sessions.Application.Services;
using Sessions.Domain.Models;

namespace Sessions.Application.Tools;

/// <summary>The wire form of "which timed swims did I log lately" - how the chat's model finds the swim it is asked to change.</summary>
public static class FindTimedSwimsTool
{
    public const string Name = "find_timed_swims";

    public const string Description =
        "Lists the user's own timed swims, most recently logged first, with their ids. Use it to get the id of a swim before changing, deleting or " +
        "restoring it, unless an earlier result in this chat already gives the id. Never make up an id. If more than one swim could be the one the user " +
        "means, ask which. Set deleted to true to list deleted swims (most recently deleted first) when the user wants one back. " +
        "All filters are optional.";

    public const string Schema = """
        {"type":"object","properties":{
        "from":{"type":"string","description":"earliest date swum, yyyy-MM-dd"},
        "to":{"type":"string","description":"latest date swum, yyyy-MM-dd"},
        "dist":{"type":"number"},
        "stroke":{"type":"string","enum":["free","back","breast","fly","im"]},
        "deleted":{"type":"boolean"},
        "limit":{"type":"integer","description":"1-25, default 10"}
        }}
        """;

    /// <exception cref="InvalidTimedSwimException">The input cannot be read.</exception>
    public static RecentTimedSwimsQuery Parse(string inputJson)
    {
        var input = TimedSwimToolInput.Read<Input>(inputJson);
        return new RecentTimedSwimsQuery(input.From, input.To, input.Dist, input.Stroke, input.Deleted ?? false, input.Limit ?? 10);
    }

    public static string Format(IReadOnlyList<TimedSwimView> found) =>
        SessionJson.Serialize(new { found = found.Count, swims = found.Select(CreateTimedSwimsTool.Summary).ToList() });

    private sealed record Input(DateOnly? From, DateOnly? To, decimal? Dist, Stroke? Stroke, bool? Deleted, int? Limit);
}
