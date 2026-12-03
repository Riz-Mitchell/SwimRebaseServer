namespace Ai.Application.Options;

public sealed class AiTitleOptions
{
    public const string SectionName = "Ai:Titles";

    /// <summary>When off, chats keep the title cut from their first message.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Cheap model used to name a chat - never the user-facing chat model.</summary>
    public string Model { get; set; } = "claude-haiku-5-5";

    /// <summary>
    /// Output cap for the title call. Claude Haiku 5.5 thinks by default and thinking counts toward this cap, so it is sized for thinking
    /// plus a few words - a cap sized for the title alone can end the call before any title is written.
    /// </summary>
    public int MaxTokens { get; set; } = 1024;

    /// <summary>
    /// Thinking effort for the title call (low, medium, high, xhigh, max); null leaves the model's default (<c>medium</c> on Claude Haiku 5.5).
    /// Naming a chat is trivial and has to beat <see cref="TimeoutSeconds"/>, so it runs low. Levels are model-specific: re-check before changing the model.
    /// </summary>
    public string? Effort { get; set; } = "low";

    /// <summary>The title is only worth having if it arrives with the reply; past this the chat keeps its first title.</summary>
    public int TimeoutSeconds { get; set; } = 8;
}
