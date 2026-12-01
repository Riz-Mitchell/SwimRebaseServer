using System.Text.Json;
using System.Text.Json.Serialization;
using Sessions.Application.Services;
using Sessions.Domain.Models;

namespace SwimRebase.Tests.Sessions;

public class TimedSwimServiceTests
{
    private static readonly Guid User = Guid.NewGuid();

    private static (TimedSwimService Service, InMemoryTimedSwimRepository Repo) Build(InMemorySessionRepository? sessions = null)
    {
        var repo = new InMemoryTimedSwimRepository();
        return (new TimedSwimService(repo, sessions ?? new InMemorySessionRepository(), new NoOpUnitOfWork()), repo);
    }

    private static LogTimedSwimRequest Request(decimal dist = 25, double seconds = 12.4, int? intensity = 100, List<ResistanceItem>? gear = null, Guid? sessionId = null) =>
        new(sessionId, new DateOnly(2026, 11, 23), PoolCourse.Scm, dist, Stroke.Free, SwimMode.Swim, seconds, intensity, StartType.Dive, FinishReference.Head, gear, null);

    [Fact]
    public async Task Logging_keeps_the_intensity_and_gear_sent()
    {
        var (service, repo) = Build();

        var view = await service.LogAsync(User, Request(gear: [new() { Kind = ResistanceKind.Sponges, Count = 2 }, new() { Kind = ResistanceKind.Parachute, WidthCm = 30, HeightCm = 20 }]), default);

        Assert.Equal(100, view.Intensity);
        Assert.Equal([ResistanceKind.Sponges, ResistanceKind.Parachute], view.Resistances.Select(r => r.Kind));
        Assert.Equal(600m, view.Resistances[1].AreaCm2);
        Assert.Single(repo.Swims);
    }

    [Fact]
    public async Task An_invalid_swim_is_rejected_and_not_saved()
    {
        var (service, repo) = Build();

        var ex = await Assert.ThrowsAsync<InvalidTimedSwimException>(() => service.LogAsync(User, Request(gear: [new() { Kind = ResistanceKind.Sponges }]), default));

        Assert.Contains(ex.Problems, p => p.Contains("needs count"));
        Assert.Empty(repo.Swims);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(85)]
    [InlineData(100)]
    [InlineData(null)]
    public async Task Intensity_is_saved_exactly_as_sent_and_may_be_left_out(int? intensity)
    {
        var (service, repo) = Build();

        var view = await service.LogAsync(User, Request(intensity: intensity), default);

        Assert.Equal(intensity, view.Intensity);
        Assert.Equal(intensity, repo.Swims.Single().Intensity);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(101)]
    public async Task Intensity_outside_1_to_100_is_rejected_and_not_saved(int intensity)
    {
        var (service, repo) = Build();

        var ex = await Assert.ThrowsAsync<InvalidTimedSwimException>(() => service.LogAsync(User, Request(intensity: intensity), default));

        Assert.Contains("intensity must be between 1 and 100", ex.Problems);
        Assert.Empty(repo.Swims);
    }

    [Theory]
    [InlineData(Stroke.Free, SwimMode.Swim)]
    [InlineData(Stroke.Back, SwimMode.Kick)]
    [InlineData(Stroke.Breast, SwimMode.Pull)]
    [InlineData(Stroke.Fly, SwimMode.Swim)]
    [InlineData(Stroke.Im, SwimMode.Kick)]
    public async Task Each_allowed_stroke_and_mode_is_saved_as_sent(Stroke stroke, SwimMode mode)
    {
        var (service, _) = Build();

        var view = await service.LogAsync(User, Request() with { Stroke = stroke, Mode = mode }, default);

        Assert.Equal((stroke, mode), (view.Stroke, view.Mode));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Stroke.Choice)]
    [InlineData((Stroke)99)]
    public async Task A_missing_or_disallowed_stroke_is_rejected_on_log_and_update(Stroke? stroke)
    {
        var (service, repo) = Build();
        var logged = await service.LogAsync(User, Request(), default);
        var bad = Request(seconds: 11.0) with { Stroke = stroke };

        var onLog = await Assert.ThrowsAsync<InvalidTimedSwimException>(() => service.LogAsync(User, bad, default));
        await Assert.ThrowsAsync<InvalidTimedSwimException>(() => service.UpdateAsync(User, logged.Id, bad, default));

        Assert.Equal("stroke is required and must be one of Free, Back, Breast, Fly, Im", Assert.Single(onLog.Problems));
        Assert.Equal(12.4, Assert.Single(repo.Swims).Seconds);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(SwimMode.Drill)]
    [InlineData(SwimMode.Scull)]
    [InlineData((SwimMode)42)]
    public async Task A_missing_or_disallowed_mode_is_rejected_on_log_and_update(SwimMode? mode)
    {
        var (service, repo) = Build();
        var logged = await service.LogAsync(User, Request(), default);
        var bad = Request(seconds: 11.0) with { Mode = mode };

        var onLog = await Assert.ThrowsAsync<InvalidTimedSwimException>(() => service.LogAsync(User, bad, default));
        await Assert.ThrowsAsync<InvalidTimedSwimException>(() => service.UpdateAsync(User, logged.Id, bad, default));

        Assert.Equal("mode is required and must be one of Swim, Kick, Pull", Assert.Single(onLog.Problems));
        Assert.Equal(12.4, Assert.Single(repo.Swims).Seconds);
    }

    [Fact]
    public async Task A_request_body_without_a_stroke_or_mode_does_not_default_to_a_freestyle_swim()
    {
        var (service, repo) = Build();
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
        var request = JsonSerializer.Deserialize<LogTimedSwimRequest>("""{ "performedOn": "2026-11-23", "course": "Scm", "dist": 25, "seconds": 12.4 }""", options)!;

        var ex = await Assert.ThrowsAsync<InvalidTimedSwimException>(() => service.LogAsync(User, request, default));

        Assert.Equal(2, ex.Problems.Count);
        Assert.Empty(repo.Swims);
    }

    [Theory]
    [InlineData(40.0)]
    [InlineData(30.7)]
    [InlineData(null)]
    public async Task The_stroke_rate_is_saved_as_sent_and_never_derived_from_the_splits(double? rate)
    {
        var (service, repo) = Build();

        var view = await service.LogAsync(User, Request() with { StrokeRateCyclesPerMinute = rate, Splits = [new(12.5m, 6, 58)] }, default);

        Assert.Equal(rate, view.StrokeRateCyclesPerMinute);
        Assert.Equal(rate, repo.Swims.Single().StrokeRateCyclesPerMinute);
    }

    [Fact]
    public async Task Updating_without_a_stroke_rate_clears_it()
    {
        var (service, _) = Build();
        var logged = await service.LogAsync(User, Request() with { StrokeRateCyclesPerMinute = 50 }, default);

        Assert.Null((await service.UpdateAsync(User, logged.Id, Request(), default)).StrokeRateCyclesPerMinute);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task A_stroke_rate_of_zero_or_less_is_rejected_and_not_saved(double rate)
    {
        var (service, repo) = Build();

        var ex = await Assert.ThrowsAsync<InvalidTimedSwimException>(() => service.LogAsync(User, Request() with { StrokeRateCyclesPerMinute = rate }, default));

        Assert.Contains("strokeRateCyclesPerMinute must be > 0", ex.Problems);
        Assert.Empty(repo.Swims);
    }

    [Theory]
    [InlineData(25)]
    [InlineData(30)]
    public async Task A_split_at_or_past_the_swims_distance_is_rejected_on_log_and_update(int distance)
    {
        var (service, repo) = Build();
        var logged = await service.LogAsync(User, Request(), default);
        var bad = Request(seconds: 11.0) with { Splits = [new(distance, 6, null)] };

        await Assert.ThrowsAsync<InvalidTimedSwimException>(() => service.LogAsync(User, bad, default));
        await Assert.ThrowsAsync<InvalidTimedSwimException>(() => service.UpdateAsync(User, logged.Id, bad, default));

        Assert.Equal(12.4, Assert.Single(repo.Swims).Seconds);
    }

    [Fact]
    public async Task Updating_without_an_intensity_clears_it()
    {
        var (service, _) = Build();
        var logged = await service.LogAsync(User, Request(intensity: 90), default);

        Assert.Null((await service.UpdateAsync(User, logged.Id, Request(intensity: null), default)).Intensity);
    }

    [Fact]
    public async Task Updating_replaces_the_swim_and_its_gear_but_keeps_identity()
    {
        var (service, repo) = Build();
        var logged = await service.LogAsync(User, Request(gear: [new() { Kind = ResistanceKind.Sponges, Count = 2 }]), default);

        var updated = await service.UpdateAsync(User, logged.Id, Request(seconds: 11.8, intensity: 20, gear: [new() { Kind = ResistanceKind.PowerTower, Weight = 25, WeightUnit = WeightUnit.Lbs }]), default);

        Assert.Equal(logged.Id, updated.Id);
        Assert.Equal(logged.CreatedAt, updated.CreatedAt);
        Assert.Equal(11.8, updated.Seconds);
        Assert.Equal(20, updated.Intensity);
        var tower = Assert.Single(updated.Resistances);
        Assert.Equal((ResistanceKind.PowerTower, 25m, WeightUnit.Lbs, 11.34m), (tower.Kind, tower.Weight, tower.WeightUnit, tower.WeightKg));
        Assert.Single(repo.Swims);
    }

    [Fact]
    public async Task An_invalid_update_changes_nothing()
    {
        var (service, repo) = Build();
        var logged = await service.LogAsync(User, Request(), default);

        await Assert.ThrowsAsync<InvalidTimedSwimException>(() => service.UpdateAsync(User, logged.Id, Request(seconds: 0), default));

        Assert.Equal(12.4, repo.Swims.Single().Seconds);
    }

    [Fact]
    public async Task Another_swimmers_swim_cannot_be_read_updated_or_deleted()
    {
        var (service, repo) = Build();
        var logged = await service.LogAsync(User, Request(), default);
        var stranger = Guid.NewGuid();

        await Assert.ThrowsAsync<TimedSwimNotFoundException>(() => service.GetAsync(stranger, logged.Id, default));
        await Assert.ThrowsAsync<TimedSwimNotFoundException>(() => service.UpdateAsync(stranger, logged.Id, Request(), default));
        await Assert.ThrowsAsync<TimedSwimNotFoundException>(() => service.DeleteAsync(stranger, logged.Id, default));
        Assert.Single(repo.Swims);
    }

    [Fact]
    public async Task A_swim_logged_without_a_start_or_finish_is_a_dive_with_a_hand_finish()
    {
        var (service, repo) = Build();

        var view = await service.LogAsync(User, Request() with { StartType = null, Finish = null }, default);

        Assert.Equal(StartType.Dive, view.StartType);
        Assert.Equal(FinishReference.Hand, view.Finish);
        Assert.Equal(StartType.Dive, repo.Swims.Single().StartType);
        Assert.Equal(FinishReference.Hand, repo.Swims.Single().Finish);
    }

    [Fact]
    public async Task A_stated_start_and_finish_are_kept_and_each_defaults_on_its_own()
    {
        var (service, _) = Build();

        var pushed = await service.LogAsync(User, Request() with { StartType = StartType.Push, Finish = null }, default);
        var feet = await service.LogAsync(User, Request() with { StartType = null, Finish = FinishReference.Feet }, default);

        Assert.Equal((StartType.Push, FinishReference.Hand), (pushed.StartType, pushed.Finish));
        Assert.Equal((StartType.Dive, FinishReference.Feet), (feet.StartType, feet.Finish));
    }

    [Fact]
    public async Task An_update_without_a_start_or_finish_goes_back_to_the_defaults()
    {
        var (service, _) = Build();
        var logged = await service.LogAsync(User, Request() with { StartType = StartType.Push, Finish = FinishReference.Feet }, default);

        var updated = await service.UpdateAsync(User, logged.Id, Request() with { StartType = null, Finish = null }, default);

        Assert.Equal((StartType.Dive, FinishReference.Hand), (updated.StartType, updated.Finish));
    }

    [Fact]
    public async Task Deleting_hides_the_swim_and_keeps_it()
    {
        var (service, repo) = Build();
        var logged = await service.LogAsync(User, Request(), default);

        await service.DeleteAsync(User, logged.Id, default);

        Assert.NotNull(Assert.Single(repo.Swims).DeletedAt);
        await Assert.ThrowsAsync<TimedSwimNotFoundException>(() => service.GetAsync(User, logged.Id, default));
    }

    [Fact]
    public async Task A_swim_can_be_linked_to_the_swimmers_own_session()
    {
        var sessions = new InMemorySessionRepository();
        var own = new Session { Id = Guid.NewGuid(), OwnerId = User };
        sessions.Sessions.Add(own);
        var (service, _) = Build(sessions);

        var logged = await service.LogAsync(User, Request(sessionId: own.Id), default);
        var updated = await service.UpdateAsync(User, logged.Id, Request(seconds: 12.0, sessionId: own.Id), default);

        Assert.Equal(own.Id, logged.SessionId);
        Assert.Equal(own.Id, updated.SessionId);
    }

    [Fact]
    public async Task Logging_against_another_swimmers_or_a_missing_session_is_rejected_and_not_saved()
    {
        var sessions = new InMemorySessionRepository();
        var theirs = new Session { Id = Guid.NewGuid(), OwnerId = Guid.NewGuid() };
        sessions.Sessions.Add(theirs);
        var (service, repo) = Build(sessions);

        var ex = await Assert.ThrowsAsync<InvalidTimedSwimException>(() => service.LogAsync(User, Request(sessionId: theirs.Id), default));
        await Assert.ThrowsAsync<InvalidTimedSwimException>(() => service.LogAsync(User, Request(sessionId: Guid.NewGuid()), default));

        Assert.Contains(ex.Problems, p => p.Contains("not one of your sessions"));
        Assert.Empty(repo.Swims);
    }

    [Fact]
    public async Task Updating_a_swim_onto_another_swimmers_session_is_rejected_and_changes_nothing()
    {
        var sessions = new InMemorySessionRepository();
        var theirs = new Session { Id = Guid.NewGuid(), OwnerId = Guid.NewGuid() };
        sessions.Sessions.Add(theirs);
        var (service, repo) = Build(sessions);
        var logged = await service.LogAsync(User, Request(), default);

        await Assert.ThrowsAsync<InvalidTimedSwimException>(() => service.UpdateAsync(User, logged.Id, Request(seconds: 11.0, sessionId: theirs.Id), default));

        var stored = repo.Swims.Single();
        Assert.Null(stored.SessionId);
        Assert.Equal(12.4, stored.Seconds);
    }
}
