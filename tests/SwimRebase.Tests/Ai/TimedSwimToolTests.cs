using System.Text.Json;
using Ai.Application.Interfaces;
using Ai.Application.Models;
using Ai.Infrastructure.Tools;
using Sessions.Application.Services;
using Sessions.Application.Tools;
using Sessions.Domain.Models;

namespace SwimRebase.Tests.Ai;

public class TimedSwimToolTests
{
    private static readonly Guid User = Guid.NewGuid();
    private static readonly ToolExecutionContext Context = new(User, Guid.NewGuid(), "toolu_1");

    private const string Fly = """{"performedOn":"2026-11-23","course":"scm","dist":25,"stroke":"fly","mode":"kick","seconds":15.2}""";

    private static string Call(params string[] swims) => $$"""{"swims":[{{string.Join(',', swims)}}]}""";

    private static (CreateTimedSwimsAiTool Tool, InMemoryTimedSwimRepository Repo) Build()
    {
        var repo = new InMemoryTimedSwimRepository();
        return (new CreateTimedSwimsAiTool(new TimedSwimService(repo, new InMemorySessionRepository(), new NoOpUnitOfWork())), repo);
    }

    [Fact]
    public void Creating_needs_approval_and_reading_effort_wording_does_not()
    {
        IAiTool create = Build().Tool;
        IAiTool read = new GetEffortMappingsAiTool(null!, null!);

        Assert.Equal(ToolInteractionKind.Approval, ((IAiToolDefinition)create).Interaction);
        Assert.Equal(ToolInteractionKind.Auto, ((IAiToolDefinition)read).Interaction);
        Assert.All([create.JsonSchema, read.JsonSchema], schema => JsonDocument.Parse(schema).Dispose());
    }

    [Fact]
    public async Task Several_swims_are_saved_for_the_caller_with_their_gear_and_a_resource_each()
    {
        var (tool, repo) = Build();
        const string resisted = """
            {"performedOn":"2026-11-23","course":"scy","dist":50,"stroke":"free","mode":"swim","seconds":31.4,"intensity":85,"startType":"push",
             "resistances":[{"kind":"powerTower","weight":25,"weightUnit":"lbs"},{"kind":"dragSuit"}],"splits":[{"distanceFromStart":25,"seconds":15}]}
            """;

        var result = await tool.ExecuteAsync(Context, Call(Fly, resisted), default);

        Assert.Equal(2, result.AffectedCount);
        Assert.All(repo.Swims, s => Assert.Equal(User, s.OwnerId));
        Assert.Equal((StartType.Dive, FinishReference.Hand, (int?)null), (repo.Swims[0].StartType, repo.Swims[0].Finish, repo.Swims[0].Intensity));
        Assert.Equal((StartType.Push, (int?)85, 2), (repo.Swims[1].StartType, repo.Swims[1].Intensity, repo.Swims[1].Resistances.Count));
        Assert.Equal(repo.Swims.Select(s => s.Id), result.Resources!.Select(r => r.Id));
        Assert.All(result.Resources!, r => Assert.Equal(ToolResourceKinds.TimedSwim, r.Kind));
    }

    [Fact]
    public async Task A_session_or_owner_id_sent_by_the_model_is_ignored()
    {
        var (tool, repo) = Build();
        var swim = Fly.Replace("{", $$"""{"sessionId":"{{Guid.NewGuid()}}","ownerId":"{{Guid.NewGuid()}}",""");

        await tool.ExecuteAsync(Context, Call(swim), default);

        Assert.Equal(((Guid?)null, User), (repo.Swims.Single().SessionId, repo.Swims.Single().OwnerId));
    }

    [Fact]
    public async Task One_invalid_swim_saves_none_and_names_the_swim_to_fix()
    {
        var (tool, repo) = Build();

        var ex = await Assert.ThrowsAsync<InvalidTimedSwimException>(() => tool.ExecuteAsync(Context, Call(Fly, Fly.Replace("\"fly\"", "\"choice\"")), default));

        Assert.StartsWith("swims[1]: stroke is required", Assert.Single(ex.Problems));
        Assert.Empty(repo.Swims);
    }

    [Theory]
    [InlineData("\"performedOn\":\"2026-11-23\",", "", "performedOn is required")]
    [InlineData("\"course\":\"scm\",", "", "course is required")]
    [InlineData("\"scm\"", "99", "course is required")]
    [InlineData("\"stroke\":\"fly\",", "", "stroke is required")]
    [InlineData("\"mode\":\"kick\",", "", "mode is required")]
    [InlineData(",\"seconds\":15.2", "", "seconds must be > 0")]
    [InlineData("\"dist\":25", "\"dist\":25,\"startType\":7", "startType must be")]
    [InlineData("\"dist\":25", "\"dist\":25,\"finish\":7", "finish must be")]
    [InlineData("\"dist\":25", "\"dist\":25,\"resistances\":[null]", "empty entries")]
    [InlineData("\"fly\"", "\"butterfly\"", "could not read")]
    public async Task A_missing_or_unknown_value_is_rejected_rather_than_defaulted(string find, string replace, string problem)
    {
        var (tool, repo) = Build();

        var ex = await Assert.ThrowsAsync<InvalidTimedSwimException>(() => tool.ExecuteAsync(Context, Call(Fly.Replace(find, replace)), default));

        Assert.Contains(ex.Problems, p => p.Contains(problem));
        Assert.Empty(repo.Swims);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(TimedSwimService.MaxPerBatch + 1)]
    public async Task A_call_needs_between_one_and_the_maximum_number_of_swims(int count)
    {
        var (tool, repo) = Build();

        await Assert.ThrowsAsync<InvalidTimedSwimException>(() => tool.ExecuteAsync(Context, Call([.. Enumerable.Repeat(Fly, count)]), default));

        Assert.Empty(repo.Swims);
    }

    [Fact]
    public async Task The_approval_preview_shows_each_swim_and_is_empty_for_unreadable_input()
    {
        var (tool, repo) = Build();

        var preview = await tool.PreviewAsync(User, Call(Fly, Fly), default);

        Assert.Contains("1. 2026-11-23 | SCM | 25m Fly Kick | 15.2 s | no intensity | Dive start, Hand finish", preview);
        Assert.Contains("\n2. ", preview);
        Assert.Null(await tool.PreviewAsync(User, "not json", default));
        Assert.Null(await tool.PreviewAsync(User, "{}", default));
        Assert.Empty(repo.Swims);
    }

    [Fact]
    public async Task Effort_mappings_are_only_the_callers_saved_terms_and_custom_scale()
    {
        var terms = new InMemoryUserEffortTermRepository();
        terms.Terms.Add(new UserEffortTerm { Id = Guid.NewGuid(), OwnerId = User, Phrase = "race pace", Percent = 95 });
        terms.Terms.Add(new UserEffortTerm { Id = Guid.NewGuid(), OwnerId = User, Phrase = "cruise", Percent = 60 });
        terms.Terms.Add(new UserEffortTerm { Id = Guid.NewGuid(), OwnerId = Guid.NewGuid(), Phrase = "someone else", Percent = 10 });
        var preferences = new InMemoryPreferencesRepository();
        preferences.Rows.Add(new SessionPreferences { OwnerId = User, CustomEffortScaleJson = """[{"key":"easy","label":"Easy","min":1,"max":60},{"key":"hard","label":"Hard","min":61,"max":100}]""" });
        var tool = new GetEffortMappingsAiTool(TestSessions.Terms(terms), new SessionPreferencesService(preferences, new NoOpUnitOfWork()));

        var result = await tool.ExecuteAsync(Context, "{}", default);

        using var json = JsonDocument.Parse(result.ResultJson);
        Assert.Equal(["cruise", "race pace"], json.RootElement.GetProperty("savedTerms").EnumerateArray().Select(t => t.GetProperty("phrase").GetString()));
        Assert.Equal(2, json.RootElement.GetProperty("customScale").GetArrayLength());
        Assert.DoesNotContain("someone else", result.ResultJson);
    }
}
