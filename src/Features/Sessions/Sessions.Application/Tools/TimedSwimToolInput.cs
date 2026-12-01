using System.Text.Json;
using Sessions.Application.Services;
using Sessions.Domain.Models;

namespace Sessions.Application.Tools;

/// <summary>Reads a timed swim tool's input, turning unreadable JSON into a problem the model can act on.</summary>
internal static class TimedSwimToolInput
{
    /// <exception cref="InvalidTimedSwimException">The input cannot be read.</exception>
    public static T Read<T>(string inputJson)
    {
        try
        {
            return SessionJson.Deserialize<T>(string.IsNullOrWhiteSpace(inputJson) ? "{}" : inputJson);
        }
        catch (JsonException ex)
        {
            throw new InvalidTimedSwimException([$"could not read the input: {ex.Message}"]);
        }
    }
}
