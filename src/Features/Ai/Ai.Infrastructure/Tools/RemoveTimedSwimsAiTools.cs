using Ai.Application.Interfaces;
using Ai.Application.Models;
using Sessions.Application.Services;
using Sessions.Application.Tools;

namespace Ai.Infrastructure.Tools;

/// <summary>What deleting and restoring share: both take swim ids, are gated, and may auto-save because each undoes the other.</summary>
public abstract class TimedSwimIdsAiTool(TimedSwimService timedSwims) : IAiTool, IToolPreview, IAutoSaveTool
{
    protected TimedSwimService TimedSwims => timedSwims;

    public abstract string Name { get; }

    public abstract string DisplayName { get; }

    public abstract ToolEffect Effect { get; }

    public abstract string Description { get; }

    public abstract AutoSaveKind AutoSaveKind { get; }

    protected abstract string PreviewHeading { get; }

    public string JsonSchema => TimedSwimIdsInput.Schema;

    public bool RequiresApproval => true;

    public abstract Task<ToolExecutionResult> ExecuteAsync(ToolExecutionContext context, string inputJson, CancellationToken cancellationToken);

    public Task<int?> AutoSaveCountAsync(Guid userId, string inputJson, CancellationToken cancellationToken)
    {
        try
        {
            var count = TimedSwimIdsInput.Parse(inputJson).Count;
            return Task.FromResult<int?>(count > TimedSwimService.MaxPerBatch ? 0 : count);
        }
        catch (InvalidTimedSwimException)
        {
            return Task.FromResult<int?>(0);
        }
    }

    public async Task<string?> PreviewAsync(Guid userId, string inputJson, CancellationToken cancellationToken)
    {
        try
        {
            var swims = await timedSwims.FindManyIncludingDeletedAsync(userId, TimedSwimIdsInput.Parse(inputJson), cancellationToken);
            return swims.Count == 0 ? null : TimedSwimIdsInput.Preview(PreviewHeading, swims);
        }
        catch (InvalidTimedSwimException)
        {
            return null;
        }
    }

    protected static ToolExecutionResult Result(string json, IReadOnlyList<TimedSwimView> changed, string action) => new(
        json,
        AffectedCount: changed.Count,
        changed.Select(v => new ToolResource(ToolResourceKinds.TimedSwim, v.Id, action, CreateTimedSwimsTool.Label(v))).ToList());
}

public sealed class DeleteTimedSwimsAiTool(TimedSwimService timedSwims) : TimedSwimIdsAiTool(timedSwims)
{
    public override string Name => DeleteTimedSwimsTool.Name;

    public override string DisplayName => "Deleting timed swims";

    public override ToolEffect Effect => ToolEffect.Destructive;

    public override string Description => DeleteTimedSwimsTool.Description;

    public override AutoSaveKind AutoSaveKind => AutoSaveKind.Delete;

    protected override string PreviewHeading => "Delete:";

    public override async Task<ToolExecutionResult> ExecuteAsync(ToolExecutionContext context, string inputJson, CancellationToken cancellationToken)
    {
        var deleted = await TimedSwims.DeleteManyAsync(context.UserId, TimedSwimIdsInput.Parse(inputJson), cancellationToken);
        return Result(DeleteTimedSwimsTool.Format(deleted), deleted, ToolResourceActions.Deleted);
    }
}

public sealed class RestoreTimedSwimsAiTool(TimedSwimService timedSwims) : TimedSwimIdsAiTool(timedSwims)
{
    public override string Name => RestoreTimedSwimsTool.Name;

    public override string DisplayName => "Restoring timed swims";

    public override ToolEffect Effect => ToolEffect.Creative;

    public override string Description => RestoreTimedSwimsTool.Description;

    public override AutoSaveKind AutoSaveKind => AutoSaveKind.Restore;

    protected override string PreviewHeading => "Restore:";

    public override async Task<ToolExecutionResult> ExecuteAsync(ToolExecutionContext context, string inputJson, CancellationToken cancellationToken)
    {
        var restored = await TimedSwims.RestoreManyAsync(context.UserId, TimedSwimIdsInput.Parse(inputJson), cancellationToken);
        return Result(RestoreTimedSwimsTool.Format(restored), restored, ToolResourceActions.Updated);
    }
}
