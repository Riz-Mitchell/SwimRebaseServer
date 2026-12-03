namespace Ai.Application.Options;

public sealed class ChatCompactionOptions
{
    public const string SectionName = "Ai:Compaction";

    /// <summary>Once live (non-compacted) messages exceed this count, the oldest are folded into a summary.</summary>
    public int MaxLiveMessagesBeforeCompaction { get; set; } = 24;

    /// <summary>Most-recent messages always kept verbatim, even after compaction runs.</summary>
    public int MessagesToRetainAfterCompaction { get; set; } = 8;

    /// <summary>Cheap model used for the internal summarization call - never the user-facing chat model.</summary>
    public string SummarizationModel { get; set; } = "claude-haiku-5-5";

    /// <summary>
    /// Output cap for the summary call. Claude Haiku 5.5 thinks by default and thinking counts toward this cap, so it has to leave room
    /// for thinking as well as the summary - a cap sized for the summary alone can end the call before any summary text is written.
    /// </summary>
    public int SummarizationMaxTokens { get; set; } = 4096;

    /// <summary>
    /// Thinking effort for the summary call (low, medium, high, xhigh, max); null leaves the model's default (<c>medium</c> on Claude Haiku 5.5).
    /// Summarizing is mechanical, and thinking is billed as output, so it runs low. Levels are model-specific: re-check before changing the model.
    /// </summary>
    public string? SummarizationEffort { get; set; } = "low";
}
