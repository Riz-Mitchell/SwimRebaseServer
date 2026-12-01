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
/// Logs, edits, deletes, restores and reads timed swims. Independent of <see cref="SessionService"/>'s tree/fact pipeline - a timed swim is a
/// standalone performance record, not a training-volume one, though it may optionally point at the session it was swum during.
/// </summary>
public sealed class TimedSwimService(
    ITimedSwimRepository timedSwims,
    ISessionRepository sessions,
    [FromKeyedServices(SessionsKeys.UnitOfWork)] IUnitOfWork unitOfWork,
    ILogger<TimedSwimService>? logger = null,
    TimeProvider? clock = null)
{
    private readonly ILogger<TimedSwimService> _logger = logger ?? NullLogger<TimedSwimService>.Instance;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>The most swims <see cref="ListRecentAsync"/> returns.</summary>
    public const int MaxRecent = 25;

    /// <summary>The most swims <see cref="LogManyAsync"/> saves in one go.</summary>
    public const int MaxPerBatch = 50;

    /// <exception cref="InvalidTimedSwimException">The swim is not valid.</exception>
    public async Task<TimedSwimView> LogAsync(Guid userId, LogTimedSwimRequest request, CancellationToken cancellationToken)
    {
        var (splits, resistances) = Check(userId, request);
        await CheckSessionAsync(userId, request.SessionId, cancellationToken);
        var timedSwim = Create(userId, request, splits, resistances, _clock.GetUtcNow());

        timedSwims.Add(timedSwim);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("[{ClassName}] Logged timed swim {TimedSwimId} ({Dist} {Stroke} in {Seconds}s) for user {UserId}, session {SessionId}",
            nameof(TimedSwimService), timedSwim.Id, timedSwim.Dist, timedSwim.Stroke, timedSwim.Seconds, userId, timedSwim.SessionId);
        return TimedSwimView.Of(timedSwim);
    }

    /// <summary>Logs several swims together: all are saved, or none when any one is not valid.</summary>
    /// <param name="sourceKey">Names the request being carried out. Running the same one again returns what it saved the first time.</param>
    /// <exception cref="InvalidTimedSwimException">There are no swims or too many, or one is not valid; each problem names its swim.</exception>
    public async Task<IReadOnlyList<TimedSwimView>> LogManyAsync(
        Guid userId, IReadOnlyList<LogTimedSwimRequest> requests, CancellationToken cancellationToken, string? sourceKey = null)
    {
        if (sourceKey is not null && await timedSwims.FindBySourceKeyAsync(userId, sourceKey, cancellationToken) is { Count: > 0 } already)
        {
            _logger.LogWarning("[{ClassName}] {SourceKey} had already saved {Count} timed swim(s) for user {UserId}; nothing was added",
                nameof(TimedSwimService), sourceKey, already.Count, userId);
            return already.Select(TimedSwimView.Of).ToList();
        }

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

        var now = _clock.GetUtcNow();
        var created = checkedSwims.Select((c, i) =>
        {
            var swim = Create(userId, c.Request, c.Result.Splits, c.Result.Resistances, now.AddTicks(i * TimeSpan.TicksPerMicrosecond));
            swim.SourceKey = sourceKey is null ? null : $"{sourceKey}:{i}";
            return swim;
        }).ToList();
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

    /// <summary>
    /// Changes only what <paramref name="patch"/> names. The result is validated as a whole, and the swim as it was is returned with it,
    /// so the change can be undone with another.
    /// </summary>
    /// <exception cref="InvalidTimedSwimException">There is nothing to change, or the changed swim would not be valid.</exception>
    /// <exception cref="TimedSwimNotFoundException">There is no such swim for this user.</exception>
    public async Task<(TimedSwimView Before, TimedSwimView After)> PatchAsync(Guid userId, Guid id, TimedSwimPatch patch, CancellationToken cancellationToken)
    {
        if (patch.IsEmpty)
        {
            throw Rejected(userId, ["say what to change"]);
        }

        if ((patch.ClearIntensity && patch.Intensity is not null) || (patch.ClearStrokeRate && patch.StrokeRateCyclesPerMinute is not null))
        {
            throw Rejected(userId, ["a value cannot be both set and cleared"]);
        }

        var timedSwim = await timedSwims.FindForUpdateAsync(userId, id, cancellationToken) ?? throw NotFound(userId, id);
        var before = TimedSwimView.Of(timedSwim);
        var request = new LogTimedSwimRequest(
            before.SessionId,
            patch.PerformedOn ?? before.PerformedOn,
            patch.Course ?? before.Course,
            patch.Dist ?? before.Dist,
            patch.Stroke ?? before.Stroke,
            patch.Mode ?? before.Mode,
            patch.Seconds ?? before.Seconds,
            patch.ClearIntensity ? null : patch.Intensity ?? before.Intensity,
            patch.StartType ?? before.StartType,
            patch.Finish ?? before.Finish,
            patch.Resistances ?? [.. before.Resistances],
            patch.Splits ?? before.Splits.Select(s => new SplitDto(s.DistanceFromStart, s.Seconds, s.StrokeRateCyclesPerMinute)).ToList(),
            patch.ClearStrokeRate ? null : patch.StrokeRateCyclesPerMinute ?? before.StrokeRateCyclesPerMinute);
        var (splits, resistances) = Check(userId, request);

        Apply(timedSwim, request, splits);
        if (patch.Resistances is not null)
        {
            timedSwims.ReplaceResistances(timedSwim, [.. resistances.Select(r => TimedSwimResistance.From(timedSwim.Id, r))]);
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("[{ClassName}] Changed timed swim {TimedSwimId} for user {UserId}", nameof(TimedSwimService), id, userId);
        return (before, TimedSwimView.Of(timedSwim));
    }

    /// <summary>The swim is kept, marked deleted, so it can be restored.</summary>
    /// <exception cref="TimedSwimNotFoundException">There is no such swim for this user.</exception>
    public async Task DeleteAsync(Guid userId, Guid id, CancellationToken cancellationToken)
    {
        var timedSwim = await timedSwims.FindForUpdateAsync(userId, id, cancellationToken) ?? throw NotFound(userId, id);
        timedSwim.DeletedAt = _clock.GetUtcNow();
        await unitOfWork.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("[{ClassName}] Deleted timed swim {TimedSwimId} for user {UserId}", nameof(TimedSwimService), id, userId);
    }

    /// <summary>Deletes several swims together. One already deleted stays as it is, so repeating the call is safe.</summary>
    /// <returns>The swims this call deleted.</returns>
    /// <exception cref="TimedSwimNotFoundException">One is not this user's swim; nothing is changed.</exception>
    public Task<IReadOnlyList<TimedSwimView>> DeleteManyAsync(Guid userId, IReadOnlyList<Guid> ids, CancellationToken cancellationToken) =>
        SetDeletedAsync(userId, ids, delete: true, cancellationToken);

    /// <summary>Brings deleted swims back. One that is not deleted stays as it is.</summary>
    /// <returns>The swims this call restored.</returns>
    /// <exception cref="TimedSwimNotFoundException">One is not this user's swim; nothing is changed.</exception>
    public Task<IReadOnlyList<TimedSwimView>> RestoreManyAsync(Guid userId, IReadOnlyList<Guid> ids, CancellationToken cancellationToken) =>
        SetDeletedAsync(userId, ids, delete: false, cancellationToken);

    /// <summary>The caller's swims among <paramref name="ids"/>, deleted ones included, in the order asked for; unknown ids are left out.</summary>
    public async Task<IReadOnlyList<TimedSwimView>> FindManyIncludingDeletedAsync(Guid userId, IReadOnlyList<Guid> ids, CancellationToken cancellationToken)
    {
        var found = await timedSwims.FindManyIncludingDeletedAsync(userId, ids, cancellationToken);
        return ids.Distinct().Select(id => found.FirstOrDefault(t => t.Id == id)).OfType<TimedSwim>().Select(TimedSwimView.Of).ToList();
    }

    /// <summary>The caller's latest swims, at most <see cref="MaxRecent"/>.</summary>
    public async Task<IReadOnlyList<TimedSwimView>> ListRecentAsync(Guid userId, RecentTimedSwimsQuery query, CancellationToken cancellationToken)
    {
        var found = await timedSwims.ListRecentAsync(userId, query with { Limit = Math.Clamp(query.Limit, 1, MaxRecent) }, cancellationToken);
        return found.Select(TimedSwimView.Of).ToList();
    }

    private async Task<IReadOnlyList<TimedSwimView>> SetDeletedAsync(Guid userId, IReadOnlyList<Guid> ids, bool delete, CancellationToken cancellationToken)
    {
        var wanted = ids.Distinct().ToList();
        if (wanted.Count is 0 or > MaxPerBatch)
        {
            throw Rejected(userId, [$"send between 1 and {MaxPerBatch} swim ids"]);
        }

        var found = await timedSwims.FindManyIncludingDeletedAsync(userId, wanted, cancellationToken);
        if (wanted.FirstOrDefault(id => found.All(t => t.Id != id)) is var missing && missing != Guid.Empty)
        {
            throw NotFound(userId, missing);
        }

        var changed = found.Where(t => (t.DeletedAt is null) == delete).ToList();
        var now = _clock.GetUtcNow();
        changed.ForEach(t => t.DeletedAt = delete ? now : null);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("[{ClassName}] {Action} {Count} timed swim(s) for user {UserId}", nameof(TimedSwimService), delete ? "Deleted" : "Restored", changed.Count, userId);
        return changed.Select(TimedSwimView.Of).ToList();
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

    private static TimedSwim Create(Guid userId, LogTimedSwimRequest request, List<Split> splits, List<ResistanceItem> resistances, DateTimeOffset createdAt)
    {
        var timedSwim = new TimedSwim { Id = Guid.NewGuid(), OwnerId = userId, CreatedAt = createdAt };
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

    /// <summary>Like <see cref="GetAsync"/>, for a caller to whom a missing swim is an ordinary answer.</summary>
    public async Task<TimedSwimView?> FindOrDefaultAsync(Guid userId, Guid id, CancellationToken cancellationToken) =>
        await timedSwims.FindAsync(userId, id, cancellationToken) is { } found ? TimedSwimView.Of(found) : null;

    public async Task<IReadOnlyList<TimedSwimView>> ListAsync(Guid userId, TimedSwimFilter filter, CancellationToken cancellationToken)
    {
        var found = await timedSwims.ListAsync(userId, filter, cancellationToken);
        _logger.LogDebug("[{ClassName}] Listed {Count} timed swim(s) for user {UserId}", nameof(TimedSwimService), found.Count, userId);
        return found.Select(TimedSwimView.Of).ToList();
    }
}
