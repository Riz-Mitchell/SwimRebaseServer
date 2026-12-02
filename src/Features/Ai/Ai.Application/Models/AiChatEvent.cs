using System.Text.Json.Serialization;

namespace Ai.Application.Models;

/// <summary>
/// What actually streams to the client over SSE. A thin, client-facing projection of the chat
/// loop's internal <see cref="ChatStreamEvent"/>s plus tool-approval and completion signals -
/// never the raw provider events.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(AiChatTextDelta), "text_delta")]
[JsonDerivedType(typeof(AiChatTurnStarted), "turn_started")]
[JsonDerivedType(typeof(AiChatToolStarted), "tool_started")]
[JsonDerivedType(typeof(AiChatToolCompleted), "tool_completed")]
[JsonDerivedType(typeof(AiChatPermissionRequired), "permission_required")]
[JsonDerivedType(typeof(AiChatPermissionResolved), "permission_resolved")]
[JsonDerivedType(typeof(AiChatQuestionAsked), "question_asked")]
[JsonDerivedType(typeof(AiChatQuestionsAsked), "questions_asked")]
[JsonDerivedType(typeof(AiChatSubAgentStarted), "sub_agent_started")]
[JsonDerivedType(typeof(AiChatSubAgentCompleted), "sub_agent_completed")]
[JsonDerivedType(typeof(AiChatTitleUpdated), "title_updated")]
[JsonDerivedType(typeof(AiChatQuotaExceeded), "quota_exceeded")]
[JsonDerivedType(typeof(AiChatUsage), "usage")]
[JsonDerivedType(typeof(AiChatCompleted), "completed")]
[JsonDerivedType(typeof(AiChatError), "error")]
[JsonDerivedType(typeof(AiChatDuplicateMessage), "duplicate_message")]
[JsonDerivedType(typeof(AiChatStopped), "stopped")]
public abstract record AiChatEvent;

public sealed record AiChatTextDelta(string Text) : AiChatEvent;

/// <summary>A new model call just started - the client can show a "thinking" indicator until the first text delta or tool event arrives.</summary>
public sealed record AiChatTurnStarted(Guid ConversationId) : AiChatEvent;

/// <summary>A tool is about to run. Fired for both auto-executed read tools and freshly-approved gated ones.</summary>
public sealed record AiChatToolStarted(Guid ConversationId, string ToolUseId, string ToolName, string DisplayName, ToolEffect Effect) : AiChatEvent;

/// <param name="Resources">What the tool created, changed or removed, for tappable cards; empty when it touched nothing the user can open.</param>
public sealed record AiChatToolCompleted(
    Guid ConversationId, string ToolUseId, string ToolName, string DisplayName, ToolEffect Effect, bool Success, int AffectedCount,
    IReadOnlyList<ToolResource>? Resources = null) : AiChatEvent;

/// <param name="Preview">A readable rendering of what approving would do (a drafted session's outline, say) for tools that can offer one; null otherwise.</param>
public sealed record AiChatPermissionRequired(
    Guid ConversationId, Guid ToolExecutionRequestId, string ToolName, string DisplayName, ToolEffect Effect, string InputJson,
    string? Preview = null) : AiChatEvent;

public sealed record AiChatPermissionResolved(Guid ConversationId, Guid ToolExecutionRequestId, bool Approved) : AiChatEvent;

/// <summary>The model is asking the user a clarifying question. `Options` are advisory quick-reply suggestions only - the user may always answer with free text.</summary>
public sealed record AiChatQuestionAsked(
    Guid ConversationId, Guid ToolExecutionRequestId, string Question, IReadOnlyList<string> Options) : AiChatEvent;

/// <summary>Token usage for the turn that just completed, so the client can show live usage without a separate poll.</summary>
public sealed record AiChatUsage(
    Guid ConversationId, string Model, long InputTokens, long OutputTokens, long CacheCreationInputTokens, long CacheReadInputTokens) : AiChatEvent;

/// <summary>
/// A tool call was refused because the user has used this week's swim-board conversions. Show the upgrade prompt; the model has been told and will
/// say so. <c>Limit</c> and <c>Used</c> count this week's conversions, which start again at <c>ResetsAt</c>.
/// </summary>
public sealed record AiChatQuotaExceeded(Guid ConversationId, int Limit, int Used, DateTimeOffset ResetsAt) : AiChatEvent;

/// <summary>A new chat has been given a generated title. Replace the one the list showed (the start of the first message); sent once, before the turn ends.</summary>
public sealed record AiChatTitleUpdated(Guid ConversationId, string Title) : AiChatEvent;

public sealed record AiChatCompleted(Guid ConversationId, Guid AssistantMessageId) : AiChatEvent;

public sealed record AiChatError(string Message) : AiChatEvent;

/// <summary>A message with this <c>clientMessageId</c> was already received, so nothing was run. Read that conversation to see what it did.</summary>
public sealed record AiChatDuplicateMessage(Guid ConversationId) : AiChatEvent;

/// <summary>
/// The reply was stopped (the stop endpoint, or a newer message). Always the last event. Anything already saving finished first; text written
/// before the stop is kept as a message marked <c>stopped</c>.
/// </summary>
public sealed record AiChatStopped(Guid ConversationId) : AiChatEvent;

public enum AskedQuestionKind
{
    /// <summary>A choice inside one set of questions - several can be asked together.</summary>
    Detail,

    /// <summary>Branches to entirely different follow-up questions: questions that depend on its answer carry a <see cref="AskedQuestionCondition"/>.</summary>
    Fork,

    /// <summary>A value the app itself asks for (a date, a pool): <see cref="AskedQuestion.FieldType"/> says which input to show.</summary>
    Field,
}

/// <summary>The question is shown only when the earlier question <paramref name="QuestionId"/> was answered with <paramref name="Option"/>.</summary>
public sealed record AskedQuestionCondition(string QuestionId, string Option);

/// <param name="Id">Stable within the questionnaire; conditions refer to it. Null for a single ad-hoc question.</param>
/// <param name="ShowIf">When set, hide the question unless its condition holds. A hidden question is answered with an empty string.</param>
/// <param name="FieldType">For <see cref="AskedQuestionKind.Field"/>: "date" (yyyy-MM-dd), "course" (one of the options) or "effortMap" (one of the options, or a percent such as "76%").</param>
public sealed record AskedQuestion(
    string Text, AskedQuestionKind Kind, IReadOnlyList<string> Options,
    string? Id = null, AskedQuestionCondition? ShowIf = null, string? FieldType = null);

/// <summary>
/// Several questions asked together; the client answers them all at once (one answer per question, in order, empty for a hidden one) via the same
/// answer endpoint. As with <see cref="AiChatQuestionAsked"/>, <c>Options</c> are quick-reply suggestions and the user may type anything.
/// </summary>
public sealed record AiChatQuestionsAsked(
    Guid ConversationId, Guid ToolExecutionRequestId, IReadOnlyList<AskedQuestion> Questions) : AiChatEvent;

/// <summary>
/// A tool call in <c>ParentConversationId</c> started a sub-agent. Every event from here until the matching
/// <see cref="AiChatSubAgentCompleted"/> that carries <c>ChildConversationId</c> belongs to it - render them under the tool call
/// <c>ToolUseId</c>. Answer its questions through the ordinary answer endpoint; cancel it with the cancel endpoint on <c>ToolExecutionRequestId</c>.
/// </summary>
public sealed record AiChatSubAgentStarted(
    Guid ParentConversationId, Guid ToolExecutionRequestId, string ToolUseId, Guid ChildConversationId, string DisplayName) : AiChatEvent;

public sealed record AiChatSubAgentCompleted(
    Guid ParentConversationId, Guid ToolExecutionRequestId, Guid ChildConversationId, string DisplayName, bool Success) : AiChatEvent;
