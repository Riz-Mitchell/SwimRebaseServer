using Ai.Application.Interfaces;
using Ai.Application.Models;
using Sessions.Application.Services;
using Sessions.Application.Tools;

namespace Ai.Infrastructure.Tools;

/// <summary>Gated. In auto-save mode only a recently logged swim is changed without asking: an older one is part of the swimmer's record.</summary>
public sealed class UpdateTimedSwimAiTool(TimedSwimService timedSwims, TimeProvider clock) : IAiTool, IToolPreview, IAutoSaveTool
{
    public string Name => UpdateTimedSwimTool.Name;

    public string DisplayName => "Changing your timed swim";

    public ToolEffect Effect => ToolEffect.Neutral;

    public string Description => UpdateTimedSwimTool.Description;

    public string JsonSchema => UpdateTimedSwimTool.Schema;

    public bool RequiresApproval => true;

    public AutoSaveKind AutoSaveKind => AutoSaveKind.Edit;

    public async Task<int?> AutoSaveCountAsync(Guid userId, string inputJson, CancellationToken cancellationToken)
    {
        Guid id;
        try
        {
            id = UpdateTimedSwimTool.Parse(inputJson).Id;
        }
        catch (InvalidTimedSwimException)
        {
            return 0;
        }

        if (await timedSwims.FindOrDefaultAsync(userId, id, cancellationToken) is not { } swim)
        {
            return 0;
        }

        return clock.GetUtcNow() - swim.CreatedAt <= UpdateTimedSwimTool.AutoSaveWindow ? 1 : null;
    }

    public async Task<ToolExecutionResult> ExecuteAsync(ToolExecutionContext context, string inputJson, CancellationToken cancellationToken)
    {
        var (id, patch) = UpdateTimedSwimTool.Parse(inputJson);
        var (before, after) = await timedSwims.PatchAsync(context.UserId, id, patch, cancellationToken);
        return new ToolExecutionResult(
            UpdateTimedSwimTool.Format(before, after),
            AffectedCount: 1,
            [new ToolResource(ToolResourceKinds.TimedSwim, after.Id, ToolResourceActions.Updated, CreateTimedSwimsTool.Label(after))]);
    }

    public async Task<string?> PreviewAsync(Guid userId, string inputJson, CancellationToken cancellationToken)
    {
        try
        {
            var (id, patch) = UpdateTimedSwimTool.Parse(inputJson);
            return await timedSwims.FindOrDefaultAsync(userId, id, cancellationToken) is { } swim ? UpdateTimedSwimTool.Preview(swim, patch) : null;
        }
        catch (InvalidTimedSwimException)
        {
            return null;
        }
    }
}
