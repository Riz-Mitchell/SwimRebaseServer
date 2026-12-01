using Ai.Application.Interfaces;
using Ai.Application.Models;
using Sessions.Application.Services;
using Sessions.Application.Tools;

namespace Ai.Infrastructure.Tools;

public sealed class FindTimedSwimsAiTool(TimedSwimService timedSwims) : IAiTool
{
    public string Name => FindTimedSwimsTool.Name;

    public string DisplayName => "Finding your timed swims";

    public ToolEffect Effect => ToolEffect.Neutral;

    public string Description => FindTimedSwimsTool.Description;

    public string JsonSchema => FindTimedSwimsTool.Schema;

    public bool RequiresApproval => false;

    public async Task<ToolExecutionResult> ExecuteAsync(ToolExecutionContext context, string inputJson, CancellationToken cancellationToken)
    {
        var found = await timedSwims.ListRecentAsync(context.UserId, FindTimedSwimsTool.Parse(inputJson), cancellationToken);
        return new ToolExecutionResult(FindTimedSwimsTool.Format(found), AffectedCount: found.Count);
    }
}
