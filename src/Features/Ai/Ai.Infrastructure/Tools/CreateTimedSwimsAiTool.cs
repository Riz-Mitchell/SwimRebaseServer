using Ai.Application.Interfaces;
using Ai.Application.Models;
using Sessions.Application.Services;
using Sessions.Application.Tools;

namespace Ai.Infrastructure.Tools;

/// <summary>Gated: it adds to the swimmer's log, so they approve the swims first unless the chat is in auto-save mode. An invalid call saves nothing and fails with what to fix.</summary>
public sealed class CreateTimedSwimsAiTool(TimedSwimService timedSwims) : IAiTool, IToolPreview, IAutoSaveTool
{
    public string Name => CreateTimedSwimsTool.Name;

    public string DisplayName => "Saving your timed swims";

    public ToolEffect Effect => ToolEffect.Creative;

    public string Description => CreateTimedSwimsTool.Description;

    public string JsonSchema => CreateTimedSwimsTool.Schema;

    public bool RequiresApproval => true;

    public AutoSaveKind AutoSaveKind => AutoSaveKind.Create;

    public Task<int?> AutoSaveCountAsync(Guid userId, string inputJson, CancellationToken cancellationToken)
    {
        try
        {
            var count = CreateTimedSwimsTool.Parse(inputJson).Count;
            return Task.FromResult<int?>(count > TimedSwimService.MaxPerBatch ? 0 : count);
        }
        catch (InvalidTimedSwimException)
        {
            return Task.FromResult<int?>(0);
        }
    }

    public async Task<ToolExecutionResult> ExecuteAsync(ToolExecutionContext context, string inputJson, CancellationToken cancellationToken)
    {
        // The tool call's own id: if this call is ever carried out again, it finds what it saved instead of adding more.
        var saved = await timedSwims.LogManyAsync(
            context.UserId, CreateTimedSwimsTool.Parse(inputJson), cancellationToken, $"{context.ConversationId:N}:{context.ToolUseId}");
        return new ToolExecutionResult(
            CreateTimedSwimsTool.Format(saved),
            AffectedCount: saved.Count,
            saved.Select(v => new ToolResource(ToolResourceKinds.TimedSwim, v.Id, ToolResourceActions.Created, CreateTimedSwimsTool.Label(v))).ToList());
    }

    public Task<string?> PreviewAsync(Guid userId, string inputJson, CancellationToken cancellationToken)
    {
        try
        {
            var swims = CreateTimedSwimsTool.Parse(inputJson);
            return Task.FromResult<string?>(swims.Count == 0 ? null : CreateTimedSwimsTool.Preview(swims));
        }
        catch (InvalidTimedSwimException)
        {
            return Task.FromResult<string?>(null);
        }
    }
}
