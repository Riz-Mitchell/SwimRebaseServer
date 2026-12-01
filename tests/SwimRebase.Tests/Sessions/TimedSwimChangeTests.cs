using Sessions.Application.Services;
using Sessions.Domain.Models;

namespace SwimRebase.Tests.Sessions;

/// <summary>Partial edits, soft delete and restore, and saving the same request only once.</summary>
public class TimedSwimChangeTests
{
    private static readonly Guid User = Guid.NewGuid();
    private readonly InMemoryTimedSwimRepository _repo = new();
    private readonly TimedSwimService _service;

    public TimedSwimChangeTests() => _service = new TimedSwimService(_repo, new InMemorySessionRepository(), new NoOpUnitOfWork());

    private static LogTimedSwimRequest Request(double seconds = 11.2) => new(
        null, new DateOnly(2026, 12, 1), PoolCourse.Scm, 25, Stroke.Free, SwimMode.Swim, seconds, 90, StartType.Push, FinishReference.Feet,
        [new ResistanceItem { Kind = ResistanceKind.Sponges, Count = 2 }], [new SplitDto(12.5m, 5, 56)], 55);

    [Fact]
    public async Task A_change_keeps_everything_it_does_not_name_and_returns_the_swim_as_it_was()
    {
        var logged = await _service.LogAsync(User, Request(), default);

        var (before, after) = await _service.PatchAsync(User, logged.Id, new TimedSwimPatch(Seconds: 11.4), default);

        Assert.Equal((11.2, 11.4), (before.Seconds, after.Seconds));
        Assert.Equal(
            (after.Intensity, after.StartType, after.Finish, after.StrokeRateCyclesPerMinute, after.CreatedAt),
            (90, StartType.Push, FinishReference.Feet, 55d, logged.CreatedAt));
        Assert.Equal(2, Assert.Single(after.Resistances).Count);
        Assert.Equal(12.5m, Assert.Single(after.Splits).DistanceFromStart);
    }

    [Fact]
    public async Task Optional_values_can_be_cleared_and_gear_replaced()
    {
        var logged = await _service.LogAsync(User, Request(), default);

        var (_, after) = await _service.PatchAsync(User, logged.Id, new TimedSwimPatch(Resistances: [], ClearIntensity: true, ClearStrokeRate: true), default);

        Assert.Equal(((int?)null, (double?)null, 0), (after.Intensity, after.StrokeRateCyclesPerMinute, after.Resistances.Count));
    }

    [Fact]
    public async Task A_change_that_is_empty_contradictory_or_leaves_the_swim_invalid_is_rejected()
    {
        var logged = await _service.LogAsync(User, Request(), default);

        await Assert.ThrowsAsync<InvalidTimedSwimException>(() => _service.PatchAsync(User, logged.Id, new TimedSwimPatch(), default));
        await Assert.ThrowsAsync<InvalidTimedSwimException>(() => _service.PatchAsync(User, logged.Id, new TimedSwimPatch(Intensity: 50, ClearIntensity: true), default));
        // The kept split at 5 s no longer fits a 4 s swim.
        await Assert.ThrowsAsync<InvalidTimedSwimException>(() => _service.PatchAsync(User, logged.Id, new TimedSwimPatch(Seconds: 4), default));
        Assert.Equal(11.2, _repo.Swims.Single().Seconds);
    }

    [Fact]
    public async Task A_deleted_swim_is_hidden_but_kept_and_can_be_restored()
    {
        var logged = await _service.LogAsync(User, Request(), default);

        await _service.DeleteAsync(User, logged.Id, default);

        await Assert.ThrowsAsync<TimedSwimNotFoundException>(() => _service.GetAsync(User, logged.Id, default));
        await Assert.ThrowsAsync<TimedSwimNotFoundException>(() => _service.DeleteAsync(User, logged.Id, default));
        Assert.Empty(await _service.ListRecentAsync(User, new RecentTimedSwimsQuery(), default));
        Assert.Equal(logged.Id, Assert.Single(await _service.ListRecentAsync(User, new RecentTimedSwimsQuery(Deleted: true), default)).Id);
        Assert.Empty(await _service.DeleteManyAsync(User, [logged.Id], default));

        Assert.Single(await _service.RestoreManyAsync(User, [logged.Id], default));
        Assert.Empty(await _service.RestoreManyAsync(User, [logged.Id], default));
        Assert.Equal(logged.Id, (await _service.GetAsync(User, logged.Id, default)).Id);
    }

    [Fact]
    public async Task Another_users_swim_cannot_be_changed_deleted_restored_or_listed()
    {
        var mine = await _service.LogAsync(User, Request(), default);
        var intruder = Guid.NewGuid();
        var theirs = await _service.LogAsync(intruder, Request(), default);

        await Assert.ThrowsAsync<TimedSwimNotFoundException>(() => _service.PatchAsync(intruder, mine.Id, new TimedSwimPatch(Seconds: 20), default));
        // All or none: their own swim is untouched when one id is not theirs.
        await Assert.ThrowsAsync<TimedSwimNotFoundException>(() => _service.DeleteManyAsync(intruder, [theirs.Id, mine.Id], default));
        await Assert.ThrowsAsync<TimedSwimNotFoundException>(() => _service.RestoreManyAsync(intruder, [mine.Id], default));

        Assert.All(_repo.Swims, s => Assert.Equal((null, 11.2), (s.DeletedAt, s.Seconds)));
        Assert.Equal(theirs.Id, Assert.Single(await _service.ListRecentAsync(intruder, new RecentTimedSwimsQuery(), default)).Id);
    }

    [Fact]
    public async Task The_same_source_saves_once_even_after_the_swim_is_deleted_while_real_repeats_are_kept()
    {
        var first = await _service.LogManyAsync(User, [Request(), Request()], default, "chat:toolu_1");
        await _service.DeleteAsync(User, first[0].Id, default);

        var again = await _service.LogManyAsync(User, [Request(), Request()], default, "chat:toolu_1");
        var other = await _service.LogManyAsync(User, [Request()], default, "chat:toolu_10");

        Assert.Equal(first.Select(s => s.Id), again.Select(s => s.Id));
        Assert.Single(other);
        Assert.Equal(3, _repo.Swims.Count);
    }
}
