using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sessions.Application.Interfaces;
using Sessions.Domain.Calculations;
using Sessions.Domain.Models;
using Shared.Application;

namespace Sessions.Application.Services;

/// <summary>A logged timed swim with its splits parsed.</summary>
public sealed record TimedSwimView(
    Guid Id,
    Guid? SessionId,
    DateOnly PerformedOn,
    PoolCourse Course,
    DistanceUnit Unit,
    decimal Dist,
    Stroke Stroke,
    SwimMode Mode,
    double Seconds,
    int? Intensity,
    StartType StartType,
    FinishReference Finish,
    IReadOnlyList<ResistanceItem> Resistances,
    IReadOnlyList<Split> Splits,
    double? StrokeRateCyclesPerMinute,
    DateTimeOffset CreatedAt)
{
    public static TimedSwimView Of(TimedSwim t) => new(
        t.Id, t.SessionId, t.PerformedOn, t.Course, t.Unit, t.Dist, t.Stroke, t.Mode, t.Seconds, t.Intensity,
        t.StartType, t.Finish,
        t.Resistances.Select(ResistanceItem.Of).ToList(),
        SessionJson.Deserialize<List<Split>>(t.SplitsJson), t.StrokeRateCyclesPerMinute, t.CreatedAt);
}

/// <summary>The timed swim failed validation. The message lists what to fix.</summary>
public sealed class InvalidTimedSwimException(IReadOnlyList<string> problems)
    : Exception($"The timed swim is not valid: {string.Join("; ", problems)}.")
{
    public IReadOnlyList<string> Problems { get; } = problems;
}

public sealed class TimedSwimNotFoundException(Guid id) : Exception($"No timed swim with id {id} exists for this user.");

/// <summary>
/// Logs, edits, deletes and reads timed swims. Independent of <see cref="SessionService"/>'s tree/fact pipeline - a timed swim is a
/// standalone performance record, not a training-volume one, though it may optionally point at the session it was swum during.
/// </summary>
public sealed class TimedSwimService(
    ITimedSwimRepository timedSwims,
    ISessionRepository sessions,
    [FromKeyedServices(SessionsKeys.UnitOfWork)] IUnitOfWork unitOfWork,
    ILogger<TimedSwimService>? logger = null)
{
    private readonly ILogger<TimedSwimService> _logger = logger ?? NullLogger<TimedSwimService>.Instance;

    /// <summary>The most swims <see cref="LogManyAsync"/> saves in one go.</summary>
    public const int MaxPerBatch = 50;

    /// <exception cref="InvalidTimedSwimException">The swim is not valid.</exception>
    public async Task<TimedSwimView> LogAsync(Guid userId, LogTimedSwimRequest request, CancellationToken cancellationToken)
    {
        var (splits, resistances) = Check(userId, request);
        await CheckSessionAsync(userId, request.SessionId, cancellationToken);
        var timedSwim = Create(userId, request, splits, resistances);

        timedSwims.Add(timedSwim);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("[{ClassName}] Logged timed swim {TimedSwimId} ({Dist} {Stroke} in {Seconds}s) for user {UserId}, session {SessionId}",
            nameof(TimedSwimService), timedSwim.Id, timedSwim.Dist, timedSwim.Stroke, timedSwim.Seconds, userId, timedSwim.SessionId);
        return TimedSwimView.Of(timedSwim);
    }

    /// <summary>Logs several swims together: all are saved, or none when any one is not valid.</summary>
    /// <exception cref="InvalidTimedSwimException">There are no swims or too many, or one is not valid; each problem names its swim.</exception>
    public async Task<IReadOnlyList<TimedSwimView>> LogManyAsync(Guid userId, IReadOnlyList<LogTimedSwimRequest> requests, CancellationToken cancellationToken)
    {
        if (requests.Count is 0 or > MaxPerBatch)
        {
            throw Rejected(userId, [$"send between 1 and {MaxPerBatch} swims"]);
        }

        var checkedSwims = requests.Select(request => (Request: request, Result: Inspect(request))).ToList();
        var problems = checkedSwims.SelectMany((c, i) => c.Result.Problems.Select(p => $"swims[{i}]: {p}")).ToList();
        if (problems.Count > 0)
        {
            throw Rejected(userId, problems);
        }

        foreach (var sessionId in requests.Select(r => r.SessionId).Distinct())
        {
            await CheckSessionAsync(userId, sessionId, cancellationToken);
        }

        var created = checkedSwims.Select(c => Create(userId, c.Request, c.Result.Splits, c.Result.Resistances)).ToList();
        created.ForEach(timedSwims.Add);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("[{ClassName}] Logged {Count} timed swim(s) together for user {UserId}", nameof(TimedSwimService), created.Count, userId);
        return created.Select(TimedSwimView.Of).ToList();
    }

    /// <summary>Replaces everything about a swim except its id, owner and creation time; the resistances are swapped as a whole.</summary>
    /// <exception cref="InvalidTimedSwimException">The swim is not valid.</exception>
    /// <exception cref="TimedSwimNotFoundException">There is no such swim for this user.</exception>
    public async Task<TimedSwimView> UpdateAsync(Guid userId, Guid id, LogTimedSwimRequest request, CancellationToken cancellationToken)
    {
        var (splits, resistances) = Check(userId, request);
        var timedSwim = await timedSwims.FindForUpdateAsync(userId, id, cancellationToken) ?? throw NotFound(userId, id);
        await CheckSessionAsync(userId, request.SessionId, cancellationToken);

        Apply(timedSwim, request, splits);
        timedSwims.ReplaceResistances(timedSwim, [.. resistances.Select(r => TimedSwimResistance.From(timedSwim.Id, r))]);

        await unitOfWork.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("[{ClassName}] Updated timed swim {TimedSwimId} for user {UserId}", nameof(TimedSwimService), id, userId);
        return TimedSwimView.Of(timedSwim);
    }

    /// <exception cref="TimedSwimNotFoundException">There is no such swim for this user.</exception>
    public async Task DeleteAsync(Guid userId, Guid id, CancellationToken cancellationToken)
    {
        var timedSwim = await timedSwims.FindForUpdateAsync(userId, id, cancellationToken) ?? throw NotFound(userId, id);
        timedSwims.Remove(timedSwim);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("[{ClassName}] Deleted timed swim {TimedSwimId} for user {UserId}", nameof(TimedSwimService), id, userId);
    }

    /// <summary>
    /// A swim may only point at one of the caller's own sessions. Checked here rather than left to the foreign key, which would accept
    /// another user's session and fail with a server error for an unknown one.
    /// </summary>
    private async Task CheckSessionAsync(Guid userId, Guid? sessionId, CancellationToken cancellationToken)
    {
        if (sessionId is not { } id || await sessions.ExistsAsync(userId, id, cancellationToken))
        {
            return;
        }

        _logger.LogWarning("[{ClassName}] User {UserId} tried to link a timed swim to session {SessionId}, which does not exist for them", nameof(TimedSwimService), userId, id);
        throw new InvalidTimedSwimException([$"sessionId {id} is not one of your sessions"]);
    }

    private (List<Split> Splits, List<ResistanceItem> Resistances) Check(Guid userId, LogTimedSwimRequest request)
    {
        var (splits, resistances, problems) = Inspect(request);
        return problems.Count > 0 ? throw Rejected(userId, problems) : (splits, resistances);
    }

    private static (List<Split> Splits, List<ResistanceItem> Resistances, List<string> Problems) Inspect(LogTimedSwimRequest request)
    {
        var splits = (request.Splits ?? []).Select(s => s.ToSplit()).ToList();
        var resistances = request.Resistances ?? [];
        List<string> problems =
        [
            .. TimedSwimValidator.ValidateStrokeAndMode(request.Stroke, request.Mode),
            .. TimedSwimValidator.Validate(request.Dist, request.Seconds, resistances, splits, request.Intensity, request.StrokeRateCyclesPerMinute),
        ];
        return (splits, resistances, problems);
    }

    private InvalidTimedSwimException Rejected(Guid userId, List<string> problems)
    {
        _logger.LogWarning("[{ClassName}] Rejected timed swim from user {UserId}: {Problems}", nameof(TimedSwimService), userId, string.Join("; ", problems));
        return new InvalidTimedSwimException(problems);
    }

    private static TimedSwim Create(Guid userId, LogTimedSwimRequest request, List<Split> splits, List<ResistanceItem> resistances)
    {
        var timedSwim = new TimedSwim { Id = Guid.NewGuid(), OwnerId = userId, CreatedAt = DateTimeOffset.UtcNow };
        Apply(timedSwim, request, splits);
        timedSwim.Resistances = [.. resistances.Select(r => TimedSwimResistance.From(timedSwim.Id, r))];
        return timedSwim;
    }

    /// <summary>Sets every request-driven field.</summary>
    private static void Apply(TimedSwim timedSwim, LogTimedSwimRequest request, List<Split> splits)
    {
        timedSwim.SessionId = request.SessionId;
        timedSwim.PerformedOn = request.PerformedOn;
        timedSwim.Course = request.Course;
        timedSwim.Dist = request.Dist;
        timedSwim.Stroke = request.Stroke!.Value; // Check has rejected a missing stroke or mode
        timedSwim.Mode = request.Mode!.Value;
        timedSwim.Seconds = request.Seconds;
        timedSwim.Intensity = request.Intensity;
        timedSwim.StartType = request.StartType ?? TimedSwim.DefaultStartType;
        timedSwim.Finish = request.Finish ?? TimedSwim.DefaultFinish;
        timedSwim.SplitsJson = SessionJson.Serialize(splits);
        timedSwim.StrokeRateCyclesPerMinute = request.StrokeRateCyclesPerMinute;
    }

    private TimedSwimNotFoundException NotFound(Guid userId, Guid id)
    {
        _logger.LogWarning("[{ClassName}] User {UserId} asked for timed swim {TimedSwimId}, which does not exist for them", nameof(TimedSwimService), userId, id);
        return new TimedSwimNotFoundException(id);
    }

    /// <exception cref="TimedSwimNotFoundException">There is no such swim for this user.</exception>
    public async Task<TimedSwimView> GetAsync(Guid userId, Guid id, CancellationToken cancellationToken)
    {
        var found = await timedSwims.FindAsync(userId, id, cancellationToken) ?? throw NotFound(userId, id);
        return TimedSwimView.Of(found);
    }

    public async Task<IReadOnlyList<TimedSwimView>> ListAsync(Guid userId, TimedSwimFilter filter, CancellationToken cancellationToken)
    {
        var found = await timedSwims.ListAsync(userId, filter, cancellationToken);
        _logger.LogDebug("[{ClassName}] Listed {Count} timed swim(s) for user {UserId}", nameof(TimedSwimService), found.Count, userId);
        return found.Select(TimedSwimView.Of).ToList();
    }
}
