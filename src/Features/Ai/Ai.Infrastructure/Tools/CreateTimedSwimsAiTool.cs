using Ai.Application.Interfaces;
using Ai.Application.Models;
using Sessions.Application.Services;
using Sessions.Application.Tools;

namespace Ai.Infrastructure.Tools;

/// <summary>Gated: it adds to the swimmer's log, so they approve the swims first. An invalid call saves nothing and fails with what to fix.</summary>
public sealed class CreateTimedSwimsAiTool(TimedSwimService timedSwims) : IAiTool, IToolPreview
{
    public string Name => CreateTimedSwimsTool.Name;

    public string DisplayName => "Saving your timed swims";

    public ToolEffect Effect => ToolEffect.Creative;

    public string Description => CreateTimedSwimsTool.Description;

    public string JsonSchema => CreateTimedSwimsTool.Schema;

    public bool RequiresApproval => true;

    public async Task<ToolExecutionResult> ExecuteAsync(ToolExecutionContext context, string inputJson, CancellationToken cancellationToken)
    {
        var saved = await timedSwims.LogManyAsync(context.UserId, CreateTimedSwimsTool.Parse(inputJson), cancellationToken);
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
