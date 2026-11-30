using Ai.Application.Interfaces;
using Ai.Application.Models;
using Sessions.Application.Services;
using Sessions.Application.Tools;

namespace Ai.Infrastructure.Tools;

/// <summary>Read-only: the swimmer's own effort wording and custom scale, so the model can turn their words into a percent without guessing.</summary>
public sealed class GetEffortMappingsAiTool(UserEffortTermService terms, SessionPreferencesService preferences) : IAiTool
{
    public string Name => EffortMappingsTool.Name;

    public string DisplayName => "Checking your effort wording";

    public ToolEffect Effect => ToolEffect.Neutral;

    public string Description => EffortMappingsTool.Description;

    public string JsonSchema => EffortMappingsTool.Schema;

    public bool RequiresApproval => false;

    public async Task<ToolExecutionResult> ExecuteAsync(ToolExecutionContext context, string inputJson, CancellationToken cancellationToken)
    {
        var saved = await terms.ListAsync(context.UserId, cancellationToken);
        var custom = (await preferences.GetAsync(context.UserId, cancellationToken)).CustomEffortScale;
        return new ToolExecutionResult(EffortMappingsTool.Format(saved, custom), AffectedCount: saved.Count + (custom?.Count ?? 0));
    }
}
