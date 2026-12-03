# SwimRebase REST API Reference

_Last updated: 01/12/2026_

Base URL: `https://aueast-swimrebase-pro-app.azurewebsites.net` (PRO) / `https://aueast-swimrebase-tst-app.azurewebsites.net` (TST)

All endpoints require `Authorization: Bearer <supabase-jwt>` unless stated otherwise (the only exception is the RevenueCat webhook, see [Billing](#billing--apibilling)). Requests without a valid token return `401 Unauthorized`.

---

## AI Chat — `/api/ai`

### `POST /api/ai/conversations/messages`
Start a new conversation with a message.

**Body:**
```json
{ "message": "string", "imageIds": ["guid"], "autoSave": false, "clientMessageId": "guid" }
```
`imageIds` is optional - see [Image uploads](#image-uploads) below. Each id must be an image you've already uploaded and confirmed for your own account, or the send is rejected.

`autoSave` (optional, default `false`) and `clientMessageId` (optional) are for hands-free use: see [Auto-save](#auto-save) and [Resent messages](#resent-messages).

**Response:** `text/event-stream` (SSE) — see [Streaming response shape](#streaming-response-shape) below.

---

### `POST /api/ai/conversations/{conversationId}/messages`
Continue an existing conversation.

**Path params:** `conversationId` (guid)

**Body:**
```json
{ "message": "string", "imageIds": ["guid"], "autoSave": false, "clientMessageId": "guid" }
```
`imageIds`, `autoSave` and `clientMessageId` are optional, same as above.

**Response:** `text/event-stream` (SSE).

---

### Auto-save
With `"autoSave": true`, some timed swim writes run **without** a `permission_required` card. With it `false` or left out, every write asks first. The latest message's value applies, including to a reply resumed later by `/resolve` or `/answer`, so send it on every message that should auto-save. The server enforces these limits, per reply (the limits start again when a reply resumes after `/resolve` or `/answer`):

| Tool | Runs without approval when | Otherwise |
|---|---|---|
| `create_timed_swims` | the reply has logged no more than 10 swims in all, this call included | approval |
| `update_timed_swim` | it is the reply's first edit, of a swim logged in the last 12 hours | approval |
| `delete_timed_swims` | it is the reply's first delete, of at most 10 swims | approval |
| `restore_timed_swims` | it is the reply's first restore, of at most 10 swims | approval |

A call that fails does not count towards a limit, and a call that cannot change anything (unreadable input) fails straight away without a card. `find_timed_swims` only reads, so it never asks. Every other tool, including `save_session`, asks as before.

Like every tool call, an auto-saved one streams `tool_started` before it runs and `tool_completed` only after its result is stored (see [Stop and interrupt](#stop-and-interrupt)). `tool_completed` with `success: true` and its `resources` is the confirmation that something changed.

### Resent messages
Give each new message its own `clientMessageId` (a GUID) and reuse it only when sending that same message again, for example after a lost connection. If the server already has it, nothing is run and the stream is a single `duplicate_message` event with the `conversationId` - including for a chat's first message, so no second chat is started. A duplicate does **not** mean the reply succeeded: read the conversation's messages and `/tool-requests/pending` to see what happened. If nothing happened and you want to try again, send it with a new id.

If a reply was cut off between a tool call and its result (the server crashed), the next message first records that call as interrupted (it may or may not have taken effect) so the chat can continue.

### Stop and interrupt
One reply runs at a time in a chat, across every server instance.

- **A new message interrupts.** Sending while a reply is still streaming stops that reply, then sends the new message. There is no need to call `/stop` first. The interrupted stream ends with a `stopped` event. If the old reply has not stopped within 15 seconds, the new message gets an `error` event ("The last reply is still finishing - try again in a moment.") and nothing is sent.
- **A new message settles what was waiting.** Any approval card still waiting is declined (the model is told "The user sent a new message instead of answering."), and any question still waiting is recorded as unanswered. The stream starts with a `permission_resolved` (`approved: false`) for each, so the app can clear those cards. The model does not reply to the old turn; it answers the new message. Calls in that turn that were already approved still run. A **sub-agent waiting on the user** (for example the swim-board questions) still blocks the message with an `error` event: answer it or `/cancel` it.
- **Stop.** `POST /api/ai/conversations/{conversationId}/stop` (below) stops the running reply without sending anything.
- **What a stop keeps.** Text the AI had already written is kept as an `Assistant` message with `stopped: true` (unfinished tool calls are dropped). Tools that had started finish, and their results are saved, before the reply ends; the model is not called again. If the AI had just asked for tools when the stop arrived, they don't run, and the history records them as not run.
- **Closing the stream counts as a stop.** The same rules apply, but no `stopped` event is sent because no one is listening.
- **Deciding a request while a reply runs** (`/resolve`, `/answer`, `/cancel`) is refused with an `error` event ("A reply is still running in this chat - wait for it to finish, or stop it."). It does not interrupt.
- **Tool events are safe to trust.** `tool_started` is sent before a tool runs. `tool_completed`, and any `permission_required` or `question_asked`, is sent only once the result or request is stored. If the connection drops in between, the result is still saved.

### `POST /api/ai/conversations/{conversationId}/stop`
Stops the reply running in the chat (from any device). A sub-agent's `conversationId` stops the chat it belongs to.

**Path params:** `conversationId` (guid)

**Response:** `202 Accepted` if a reply was running (its stream ends with `stopped`, usually within a second or two), `204 No Content` if nothing was running, or `404` if the conversation doesn't exist (or belongs to someone else).

### Image uploads

Images are uploaded directly to blob storage, not through this API - the flow is upload URL → PUT bytes → confirm → reference by id in a message.

#### `POST /api/ai/images/upload-url`
Request a presigned URL to upload one image directly to storage.

**Body:**
```json
{ "fileName": "string", "contentType": "image/jpeg" }
```
`contentType` must be one of `image/jpeg`, `image/png`, `image/gif`, `image/webp`.

**Response:**
```json
{ "imageId": "guid", "uploadUrl": "string", "expiresAt": "datetime" }
```
`uploadUrl` is a presigned PUT URL, valid for 15 minutes. `PUT` the raw image bytes to it directly (not through this API), with a `Content-Type` header that exactly matches the `contentType` you requested - the URL's signature is bound to that content type and the upload fails if it doesn't match.

#### `POST /api/ai/images/{imageId}/confirm`
Call this after the direct upload finishes, before referencing the image in a chat message. This is what actually verifies the bytes landed in storage - a presigned upload URL alone gives no such signal.

**Path params:** `imageId` (guid)

**Response:**
- `200 OK` `{ "imageId": "guid", "status": "Confirmed", "sizeBytes": 123 }`
- `404 Not Found` - no such image (or it isn't yours)
- `409 Conflict` - nothing has actually been uploaded to this image's URL yet
- `400 Bad Request` - the uploaded file exceeds the 5 MB limit (the object is deleted from storage automatically in this case)

Once confirmed, pass `imageId` in `imageIds` on a `POST .../messages` call to attach it to that message. Only the permanent image id is ever sent in a chat payload - never a raw storage key or a presigned URL, both of which the server resolves internally (a fresh, short-lived presigned URL is generated from the stored key every time the image is actually sent to the model, so it never depends on a URL staying valid for the life of the conversation).

#### `DELETE /api/ai/images/{imageId}`
Delete an uploaded image - removes both the blob from storage and the record of it. Only possible before the image has ever been sent in a message; once attached to a message its storage key is baked permanently into that message's content, so deleting it would break that message's image forever.

**Path params:** `imageId` (guid)

**Response:**
- `204 No Content` - deleted
- `404 Not Found` - no such image (or it isn't yours)
- `409 Conflict` - the image has already been sent in a message and can no longer be deleted

---

### `POST /api/ai/tool-requests/{toolExecutionRequestId}/resolve`
Approve or deny a gated tool call (a write/destructive action the AI wants to perform, e.g. saving a session). Returns `400`-equivalent (`error` SSE event) if the request is actually an `ask_user_question` — answer those via the `/answer` endpoint below instead.

**Path params:** `toolExecutionRequestId` (guid)

**Body:**
```json
{ "approve": true, "denialReason": null }
```
`denialReason` is optional, used only when `approve` is `false`.

**Response:** `text/event-stream` (SSE). An `error` event if a reply is still running in the chat - see [Stop and interrupt](#stop-and-interrupt).

---

### `POST /api/ai/tool-requests/{toolExecutionRequestId}/answer`
Answer a clarifying question the AI asked mid-turn (the `ask_user_question` tool - see the `question_asked` SSE event below). Returns an `error` SSE event if the request isn't actually a pending question.

**Path params:** `toolExecutionRequestId` (guid)

**Body:** one answer for a single question, or one per question (in the order asked) when a `questions_asked` event asked several at once - send exactly one of the two:
```json
{ "answer": "string" }
```
```json
{ "answers": ["string", "string"] }
```
Each answer is always free text. The `question_asked` event's `options` are AI-suggested quick replies only, never an enforced/closed set - clients should render them as tappable chips *and* always offer a free-text ("Other") input, and send whatever the user picked or typed as `answer` either way.

**Response:** `text/event-stream` (SSE).

---

### `POST /api/ai/tool-requests/{toolExecutionRequestId}/cancel`
Abandon a running sub-agent - a tool call the main chat is blocked on while a specialist talks to the user in its own conversation (see "Sub-agents" below). Whatever the sub-agent was waiting on is denied, the tool call is settled as declined, and the main chat resumes (the model is told the user cancelled). Returns an `error` SSE event if the request is not a running sub-agent (use the `toolExecutionRequestId` from the `sub_agent_started` event, or the `InProgress` entry from `/pending` after reconnecting).

**Path params:** `toolExecutionRequestId` (guid) - the *parent* request from `sub_agent_started`.

**Response:** `text/event-stream` (SSE).

---

### `GET /api/ai/conversations?sortBy={LastMessageAt|CreatedAt}&descending={bool}&includeArchived={bool}`
List the current user's conversations. All query params optional - default is `sortBy=LastMessageAt&descending=true&includeArchived=false` (most recently active first, archived chats excluded, which is also the shape of the `(UserId, IsArchived, LastMessageAt)` index). Pass `includeArchived=true` to also list archived chats.

`title` starts as the conversation's first message (truncated to ~60 chars at a word boundary) so the list is never blank. For a new chat, a cheap model then writes a short title (2-6 words) while the first reply streams, and the stream sends a `title_updated` event with it just before `completed` (see the SSE table). If that fails, times out or is turned off, the truncated title stays. A title the user set with the rename endpoint below is never overwritten, and a rename can be made at any time.

**Response:**
```json
[
  { "id": "guid", "title": "string|null", "createdAt": "datetime", "lastMessageAt": "datetime", "isArchived": false }
]
```

---

### `PATCH /api/ai/conversations/{conversationId}`
Renames a conversation.

**Path params:** `conversationId` (guid)

**Body:** `{ "title": "string" }`

**Response:** `204 No Content`, or `404` if the conversation doesn't exist (or belongs to someone else), or `400` if `title` is empty/whitespace.

---

### `POST /api/ai/conversations/{conversationId}/archive`
Archives a conversation and its entire sub-agent tree (recursively, however deep), stops any reply running in it, and auto-denies any tool request still awaiting approval anywhere in that tree (with `denialReason: "Conversation archived"`), so nothing is left silently blocked. Archived conversations are excluded from `GET /api/ai/conversations` by default, and can no longer be sent new messages (`POST .../messages` returns an `error` event) - existing history is still readable.

**Path params:** `conversationId` (guid)

**Response:** `204 No Content`, or `404` if the conversation doesn't exist (or belongs to someone else).

---

### `POST /api/ai/conversations/{conversationId}/unarchive`
Restores a single archived conversation (does not cascade to its sub-agent tree, and does not reverse any auto-denials from when it was archived).

**Path params:** `conversationId` (guid)

**Response:** `204 No Content`, or `404` if the conversation doesn't exist (or belongs to someone else).

---

### `GET /api/ai/conversations/{conversationId}/messages?before={int}&limit={int}`
Keyset-paginated message history for a conversation, newest-first. `before` (optional) is the `sequenceNumber` of the oldest message already loaded - omit for the first page, then pass `nextBefore` from the previous response to fetch older messages. `limit` optional, default 50, clamped to 1-100.

**Path params:** `conversationId` (guid)

**Response:**
```json
{
  "items": [
    { "id": "guid", "sequenceNumber": 12, "role": "User|Assistant|Tool", "content": "string",
      "images": [{ "imageId": "guid", "contentType": "image/jpeg", "url": "string" }],
      "stopped": false, "createdAt": "datetime" }
  ],
  "hasMore": true,
  "nextBefore": 8
}
```
`nextBefore` is `null` when `hasMore` is `false`.

`stopped` is `true` for an `Assistant` message whose reply was stopped part-way; `content` is the text written before the stop. Show it with a "stopped" marker.

`images` lists the images attached to that message (empty when there are none). `url` is a presigned download URL generated fresh on every request, valid for 15 minutes - render it directly, and refetch the history if it has expired. `imageId` is `null` only for images attached before ids were stored on messages.

For a `Tool`-role message, `content` is itself a JSON-encoded array (still a string field - decode it client-side), one entry per tool call resolved in that turn:
```json
[
  {
    "toolUseId": "string",
    "toolName": "get_session",
    "displayName": "Fetching your session",
    "effect": "Neutral",
    "success": true,
    "affectedCount": 6,
    "resultJson": "string"
  }
]
```
`effect` is `Neutral`/`Creative`/`Destructive` (see `tool_started`/`tool_completed` SSE events above). `affectedCount` is tool-defined - entries fetched for a read, rows created/deleted for a write. `resultJson` is the tool's full raw output (itself a JSON string) for a details/expand view. This is a UI-friendly projection only - it's derived from, and never fed back into, the exact provider-protocol content actually replayed to the model on the next turn.

---

### `GET /api/ai/conversations/{conversationId}/tool-requests/pending`
List still-open tool requests (`PendingApproval`, or `InProgress` for a running sub-agent) for a conversation, oldest first - including questions asked by any sub-agent the conversation started (their `conversationId` is the sub-agent's, not this one's). Use this to recover a conversation's state after reconnecting (e.g. after a dropped SSE connection or a server crash mid-turn) instead of relying solely on the `permission_required`/`question_asked` SSE events, which are only ever emitted once and are lost if the client wasn't connected to receive them.

**Path params:** `conversationId` (guid)

**Response:**
```json
[
  { "id": "guid", "conversationId": "guid", "status": "PendingApproval|InProgress", "assistantMessageId": "guid", "toolName": "string", "inputJson": "string", "preview": "string|null", "createdAt": "datetime" }
]
```
`preview` is a readable rendering of what approving would do, for tools that can show one (`save_session`: the drafted session's outline and total distance; `create_timed_swims`: one line per swim; `update_timed_swim`: the swim and the changes; `delete_timed_swims` and `restore_timed_swims`: the swims affected); `null` otherwise.
`toolName` is `"ask_user_question"` for a pending question (parse `question`/`options` out of `inputJson`) - resolve those via `POST /api/ai/tool-requests/{toolExecutionRequestId}/answer`. A sub-agent's question has a different `toolName` (e.g. `"ask"` for the swim-board questionnaire - parse `questions[]` out of `inputJson`; each has `id`, `q`, `kind` (`detail`, `fork` or `field`), `opts`, and optionally `showIf: { qid, opt }` and `fieldType`, exactly as in the `questions_asked` event below); answer it the same way, with `answers`. A running sub-agent (e.g. `"read_swim_board"`) is listed with `status: "InProgress"` - it blocks the conversation until its question is answered or it is cancelled, and its `id` is what the `/cancel` endpoint takes. Only `PendingApproval` entries are answerable/resolvable. Everything else is a gated write/destructive call - resolve via `.../resolve`. An empty array means the conversation has nothing outstanding - if the frontend appears "stuck" waiting for approval, calling this endpoint is the way to tell whether there's really a request to resolve or whether the client's local state is just out of sync.

---

### `GET /api/ai/usage?from={datetime}&to={datetime}`
Token usage summary for the current user. Both query params optional.

**Response:** usage summary object (shape defined by `ITokenUsageRepository.GetSummaryForUserAsync`).

---

### Sub-agents (e.g. reading a swim workout board)

Some tool calls hand the conversation to a specialist that talks to the user directly, in its own conversation, while the main chat waits. Everything still streams over the same SSE connection, so the client shows it all in one chat. Today there is one: **`read_swim_board`**. The AI calls it when the user has attached a photo of a workout board (it is only offered when the conversation contains an image) and wants it logged.

1. The main assistant's turn ends with `sub_agent_started` (`toolUseId` is the tool call to nest the following events under; `toolExecutionRequestId` is what `/cancel` takes; `childConversationId` is the specialist's conversation).
2. The specialist reads the board and asks **every** question about the swimmer's path at once, as one `questions_asked` event (its `conversationId` is `childConversationId`). Answer with `POST .../tool-requests/{toolExecutionRequestId}/answer` and `{ "answers": [...] }` - one entry per question in the event, in order, and an empty string `""` for a question that is hidden. Questions can be conditional: a question with `showIf: { questionId, option }` is shown only when the earlier question `questionId` was answered with `option` (compared case-insensitively; a fork's answer that matches no option shows none of its branches). A question hidden because its fork was answered otherwise - or because the fork it depends on is itself hidden - is left out and answered with `""`. `kind: "Field"` questions are asked by the app rather than the AI: `fieldType: "date"` (send `yyyy-MM-dd`; default to today) and `fieldType: "course"` (one of the `options`: `scy`, `scm`, `lcm`). Every other answer is either the option's number (`"2"`) or free text.
3. The answer's response stream runs the conversion: `sub_agent_completed`, then (when a valid date and course were answered) a `text_delta` and a `permission_required` for `save_session` whose `preview` is the drafted session (numbered sets and computed totals) and whose `inputJson` is `{ draftId, performedOn, course, title }` already filled in (`title` is the name the converter gave the workout, or `null`), then `completed`. No model turn happens between the answers and that card. If the date or course was missing or invalid the main assistant replies instead (a summary of the draft) and asks for what is missing.
4. While the questions wait, the main chat is blocked: sending a message returns an `error` event. To abandon it, `POST .../tool-requests/{toolExecutionRequestId}/cancel` with the id from `sub_agent_started` (or the `InProgress` entry of `/pending` after reconnecting). A sub-agent that is waiting on nothing (it was stopped as it started) is cancelled automatically by the next message. The `save_session` card does not block: a new message declines it, like any other card.
5. The result is a **draft**: it is not in the user's log yet. Approve the card with `.../resolve` to save it - the result carries the new `sessionId`, the saved session is then available under `/api/sessions`, and the response stream continues with the main assistant's confirmation. Declining (send a `denialReason` such as "the last set was kicks") makes the assistant ask what to change and edit the draft with its `edit_draft` tool; it then saves with `save_session` again. Saving the same draft twice returns the same session.

Sub-agent conversations are an implementation detail: they never appear in `GET /api/ai/conversations`, and cannot be messaged directly.

---

### Streaming response shape

The two message-sending endpoints and the tool-resolve/answer endpoints all stream Server-Sent Events. Each event is JSON with a `type` discriminator:

| `type` | Fields | Meaning |
|---|---|---|
| `text_delta` | `text` | A chunk of the assistant's reply text. When the AI declines a request, the reply is a short fixed message ("Sorry, I can't help with that request.") sent as an ordinary `text_delta`, followed by `completed` |
| `turn_started` | `conversationId` | A new model call just started — show a "thinking" indicator until text or a tool event arrives |
| `tool_started` | `conversationId`, `toolUseId`, `toolName`, `displayName`, `effect` | A tool is about to run (auto-executed read tool, an auto-saved write, or a freshly-approved gated one) — `displayName` is the UI-friendly label, e.g. "Fetching your session"; `effect` is `Neutral`/`Creative`/`Destructive` |
| `tool_completed` | `conversationId`, `toolUseId`, `toolName`, `displayName`, `effect`, `success`, `affectedCount`, `resources` | The tool finished and its result is stored — `affectedCount` is tool-defined (e.g. sessions fetched, rows created/deleted). `resources` (nullable) lists what it created, changed or removed — see [Tool resources](#tool-resources) |
| `permission_required` | `conversationId`, `toolExecutionRequestId`, `toolName`, `displayName`, `effect`, `inputJson`, `preview` | The AI wants to run a gated tool — needs a `resolve` call. `preview` (nullable) is a readable rendering of what approving would do, e.g. the drafted session for `save_session` |
| `permission_resolved` | `conversationId`, `toolExecutionRequestId`, `approved` | Confirms a resolve was recorded (sibling gated calls from the same turn still pending), or, at the start of a new message's stream, that a waiting card or question was declined because the user moved on - clear it |
| `question_asked` | `conversationId`, `toolExecutionRequestId`, `question`, `options` | The AI is asking a clarifying question — needs an `answer` call. `options` are advisory quick-reply suggestions only; always also offer free-text entry |
| `questions_asked` | `conversationId`, `toolExecutionRequestId`, `questions` | A sub-agent is asking several questions at once - needs an `answer` call with one entry in `answers` per question, in order (`""` for a hidden one). Each question is `{ text, kind, options, id, showIf, fieldType }`; `kind` is `Detail`, `Fork` or `Field`. `showIf` (`{ questionId, option }`, nullable) hides the question unless that earlier question was answered with that option; `fieldType` (`date`, `course` or `effortMap`) says which input a `Field` question needs. `options` are quick-reply suggestions only (a number or typed text both work); always offer free-text entry |
| `sub_agent_started` | `parentConversationId`, `toolExecutionRequestId`, `toolUseId`, `childConversationId`, `displayName` | A tool call started a sub-agent in its own conversation. Render everything until the matching `sub_agent_completed` as nested under that tool call (`toolUseId`) in the same chat. Its events carry `childConversationId` as their `conversationId` |
| `sub_agent_completed` | `parentConversationId`, `toolExecutionRequestId`, `childConversationId`, `displayName`, `success` | The sub-agent finished (or was cancelled); the main chat resumes right after - or, for a finished swim-board conversion with a date and course, a `permission_required` for `save_session` follows instead |
| `quota_exceeded` | `conversationId`, `limit`, `used`, `resetsAt` | A `read_swim_board` call was refused because this week's conversions are used up. Show the upgrade prompt. No conversation was started and no model call was made; the assistant is told and will say so in its reply. `resetsAt` is when the count starts again |
| `title_updated` | `conversationId`, `title` | A new chat has been given a generated title - replace the one the list showed. Sent at most once, only for a chat's first message, before `completed` (or last, if the stream ends without it). Not sent if generation failed or the user renamed the chat meanwhile |
| `usage` | `conversationId`, `model`, `inputTokens`, `outputTokens`, `cacheCreationInputTokens`, `cacheReadInputTokens` | Token usage for the turn that just completed |
| `completed` | `conversationId`, `assistantMessageId` | The turn finished normally |
| `error` | `message` | Something went wrong mid-turn |
| `duplicate_message` | `conversationId` | A message with this `clientMessageId` was already received, so nothing was run - see [Resent messages](#resent-messages) |
| `stopped` | `conversationId` | The reply was stopped (the stop endpoint, or a newer message). Always the last event. Any text already written is kept as a message with `stopped: true` - see [Stop and interrupt](#stop-and-interrupt) |

Consume with `curl -N` (disables buffering) or an `EventSource`/SSE client.

### Tool resources

`resources` on `tool_completed` (and on each tool-message entry in message history, next to `resultJson`) tells the client what a tool touched, so chat can render a tappable card and link to it without parsing the tool's own output. It is `null` when the tool touched nothing the user can open (reads, failed or declined calls).

```json
"resources": [ { "kind": "session", "id": "guid", "action": "created", "label": "Tuesday sprint set" } ]
```

| `kind` | `id` is | Open with |
|---|---|---|
| `session` | session id | `GET /api/sessions/{id}` |
| `timedSwim` | timed swim id (one resource per swim) | `GET /api/timed-swims/{id}` |

`action` is `created`, `updated` or `deleted` (a restored timed swim is `updated`). A `deleted` resource cannot be opened, so render it as a non-tappable card. `label` is a short title for the card and may be absent for `deleted`.

---

## Billing — `/api/billing`

Subscriptions are sold through the stores and managed by RevenueCat; the server only learns about them from RevenueCat's webhook. A user's **plan** is `pro` (an active paid subscription), `trial` (inside the 21-day trial that starts when onboarding completes, see `proTrial` on the profile endpoints) or `free`. Paid beats trial beats free.

Swim-board conversions (`read_swim_board`) are limited per week, Monday 00:00 UTC to the next Monday: **2** on `free`, and a fair-use ceiling (50) on `trial` and `pro`. Everything else, including viewing history and metrics, is unaffected by plan. A conversion that fails without producing a draft does not count.

### `GET /api/billing/entitlement`
```json
{
  "plan": "free",
  "trialEndsAt": "2026-10-20T03:00:00Z",
  "subscription": { "productId": "pro_monthly", "store": "APP_STORE", "expiresAt": "2026-11-20T03:00:00Z", "willRenew": true },
  "conversions": { "limit": 2, "used": 1, "resetsAt": "2026-10-12T00:00:00Z" }
}
```
The response carries a strong `ETag` (a hash of the body) and `Cache-Control: private, no-cache`; send it back as `If-None-Match` and an unchanged entitlement answers `304 Not Modified` with no body. The body has no per-request values (`resetsAt` is the next Monday 00:00 UTC), so the tag changes only when the plan, subscription or quota really changes. The server still does the lookup, so this saves bytes, not requests; to save requests, do not refetch on foreground within a minute or so of the last fetch.

`trialEndsAt` is null until onboarding completes. `subscription` is present only while the paid subscription grants access (with `willRenew: false` after a cancellation, until the paid period ends), otherwise null. `conversions.limit` is this week's limit for the plan, `used` what has been counted, `resetsAt` when it starts again.

### `POST /api/billing/revenuecat`
RevenueCat's webhook, not called by the app. It needs no bearer token; it is authenticated by the value configured as `RevenueCat:WebhookSecret`, sent as the `Authorization` header (a `Bearer ` prefix is accepted). Wrong or missing secret returns `401`; anything else returns `200`, including events that are ignored, so RevenueCat does not retry them. Events are applied once by id and never over a newer one. The user is identified by `app_user_id`, which must be the user's id (set it with `Purchases.logIn`); anonymous RevenueCat ids are ignored.

---

## Sessions — `/api/sessions`

Saved swims: a record of what was swum, logged after the fact. Today they are created by the AI's `save_session` tool (see Sub-agents above); these endpoints read them, correct them, and add them up. A session's `title` is chosen when it is saved: the one passed to `save_session` if any, else the name the converter wrote for the workout (a few words about its focus or main set, written knowing the swimmer's recent titles so they vary), else one built from what was swum (`Lane 2 - Freestyle and kick - 2,400 m`). It is at most 80 characters and is not editable after saving yet. Distances are always computed from the session's structure, never entered. Every distance (`dist`, `totalDistance`, `distanceFromStart`, metric totals) is a decimal number with at most 2 decimal places, so odd pool lengths like `12.5` work.

A session's `content` is a tree. `sets` holds **items** (`{ kind: "item", reps, timing?, parts, progression?, note? }` - `parts` is what one rep is made of, each `{ dist, stroke, mode, equip, effort, intensity? }`) and **groups** (`{ kind: "group", repeat, items }`, nesting at most 3 deep). `stroke` is `free | back | breast | fly | im | choice`; an `im` part counts as a quarter of each stroke. `intensity` is `{ percent, scale, level }`, mapped from `effort`; it is `null` when the effort could not be mapped. `percent` (1-100) is the effort as a percent of maximum and is what is stored and filtered on; `scale` is where the text came from (`words` for "easy"/"sub max", `zones` for `A0`-`A3`/`TH`/`VO2`, `percent` for "80%"); `level` is the same effort on the 1-10 tens scale, written out for clients that still read it. The `effort` text is the coach's own wording and is kept as written; the percent is worked out from it, so it can be re-mapped later. See [Effort scales](#effort-scales).

An item can be a **descend** (`Dec 1-4`, `Dec A1-TH`, `Dec 60-90%`) by carrying a `progression`: `{ span?, from?, to?, fromIntensity?, toIntensity? }`. The effort of each rep rises from `from` to `to`, and the progression replaces the parts' own effort in every total and metric (the distance of each rep is counted at that rep's effort). `span` is the number of reps one ramp covers (the `n` in `Dec 1-n`); leave it out to ramp the whole set. A set of 8 with `span: 4` is two ramps of 4, and a short last ramp covers what is left. `from` and `to` are the board's wording, kept as written, and are mapped to `fromIntensity` and `toIntensity` (`{ percent, scale, level }`) when the session is saved; an endpoint the board does not give is filled in from the swimmer's settings instead: `from` is the effort of the item's first part with one, else `defaultEffort`, and `to` is `descendTarget` (never below `from`). Those filled-in intensities have `scale: "default"`, have no `from`/`to` text, and are kept as saved when the settings change later; send the progression without `fromIntensity`/`toIntensity` to fill them again. Between two zones the reps step through the zones in between, evenly spaced with a tie going to the easier zone: `A1` to `A2` is `A1, A2` over 2 reps, `A1, A1, A2` over 3 and `A1, A1, A2, A2` over 4; any other endpoints are interpolated in percent (`60%` to `90%` over 4 reps is 60, 70, 80, 90). `build` is not a progression, it is the effort word for 75%. `400` if a descend has fewer than 2 reps, a `span` below 2 or above the item's reps, or `from` harder than `to`.

In API responses enum values are PascalCase (`Free`, `Kick`, `SendOff`; the lowercase forms above are what the AI tools read and write) and missing values are `null` rather than left out (`timing`, `note`, `effort`, `intensity`). Decode enums case-insensitively to be safe.

### `GET /api/sessions?from={date}&to={date}&limit={int}&offset={int}&include=content`
Newest first. All parameters optional (`limit` 1-100, default 50).

**Response:** array of `{ id, performedOn, title, course, unit, source, totalDistance, createdAt }`. `course` is `Scy | Scm | Lcm`, `unit` is `Yards | Metres` (yards for `Scy`), `source` is `Ai | Logged`.

`include=content` adds each session's `content` (the tree, exactly as `GET /api/sessions/{id}` returns it) to every item, so a page of full sessions is one call instead of one per session. Items then look like `{ id, performedOn, title, course, unit, source, totalDistance, createdAt, content }`; there is no `outline` in the list. With `include=content`, `limit` is capped at 20 (a larger value is treated as 20). Any other `include` value is a `400`.

### `GET /api/sessions/stats`
How many sessions the caller has saved.
**Response:** `{ "sessionCount": 12 }`. It is `0` for a user with no sessions. The count is stored and kept in step with every save and delete, so it is cheap to call and does not scan the sessions.

### `GET /api/sessions/{id}`
**Response:** the summary fields above (without `createdAt`) plus `content` (the tree) and `outline` (numbered text). `404` if it is not the caller's.

### `DELETE /api/sessions/{id}`
Permanently deletes the session. Its metrics data goes with it, so it stops counting towards `/api/sessions/metrics` and custom metrics, and `/api/sessions/stats` drops by one. Timed swims logged against it are **not** deleted: they keep everything except `sessionId`, which becomes `null`, as for a standalone swim. This cannot be undone.
**Response:** `204`, or `404` if it is not the caller's.

### `PATCH /api/sessions/{id}`
Changes a session's details; send only the fields that change: `{ "title"?: string, "performedOn"?: "yyyy-MM-dd", "course"?: "scy" | "scm" | "lcm" }`. **Response:** the session, as for `GET /api/sessions/{id}`. A new `performedOn` or `course` rebuilds the session's facts in the same save, so every metric follows. A new `course` does **not** convert distances: the tree is left as swum and only the unit it is measured in changes (`scy` is yards, `scm`/`lcm` are metres). Metrics add yards and metres up in the swimmer's `displayUnit`, so totals stay consistent. `title` is trimmed and capped at 80 characters. `400` with `{ error }` for an empty body, an empty title, or an invalid date or course; `404` for a session that is not the swimmer's.

### `POST /api/sessions/{id}/edits`
Changes a session with small path-addressed edits; the total and the per-part facts are rebuilt with it.

```json
{ "edits": [
  { "op": "insert", "path": "3", "node": { "kind": "item", "reps": 8, "parts": [{ "dist": 25, "stroke": "free", "mode": "kick", "effort": "fast" }] } },
  { "op": "remove", "path": "1.0" }
] }
```

`op` is `remove` (path) | `replace` (path, node) | `insert` (path = position to insert at, `node`) | `set_group` (`group`; empty clears it). `path` is dot-separated indexes into the outline: `"2"` is the third set, `"1.0"` the first item inside the second. Edits apply in order, each seeing the result of the ones before.

**Response:** the updated session (as for `GET`). `400` with `{ error }` (and `problems` for a session that would be invalid) if an edit is malformed or the result fails validation; nothing is changed.

### `GET /api/sessions/metrics`
Filter, group and measure what was swum. All parameters optional; repeat a parameter for several values (`strokes=fly&strokes=back`).

| Parameter | Meaning |
|---|---|
| `sessionId` | Only that saved session. Combine with `groupBy=stroke`, `mode` or `intensity` for one session's breakdown; an unknown id returns empty rows |
| `from`, `to` | Date range (yyyy-MM-dd), inclusive |
| `strokes` | `free | back | breast | fly | im | choice` (an IM part counts towards fly, back, breast and free) |
| `modes` | `swim | kick | pull | drill | scull` |
| `minPercent`, `maxPercent` | Bounds on intensity, 1-100. Distance with no stated effort counts at the swimmer's default effort (see `applyDefault`); with `applyDefault=false` setting either leaves it out |
| `minIntensity`, `maxIntensity` | The earlier 1-10 bounds, kept for existing clients: a level covers the percents of its tens band (`minIntensity=8` is 75 and above). `minPercent`/`maxPercent` win when both are sent |
| `scale` | `tens`, `zones` or `custom`: how `groupBy=intensity` buckets intensity. Omit it to use the swimmer's saved scale (`tens` until they choose one) |
| `groupBy` | Up to 2 of `stroke | mode | intensity | day | week | month | session` (weeks start Monday and are named by that date) |
| `thenBy` | A second dimension, for a request with exactly one `groupBy`: `groupBy=day&thenBy=intensity` is the same as `groupBy=day&groupBy=intensity`. `400` with any other number of `groupBy` values |
| `applyDefault` | `true` (default): distance whose effort could not be mapped is counted at the swimmer's `defaultEffort`, so it falls in that effort's band, in `avgIntensity` and in `minPercent`/`maxPercent` ranges. `false`: it stays `unspecified` and is left out of intensity ranges and averages |
| `measure` | `distance` (default), `sessions`, or `avgIntensity` (average percent, weighted by distance) |

Examples: `?strokes=fly&groupBy=month` (how much fly per month), `?minPercent=80&groupBy=week` (distance at 80%+ effort per week), `?groupBy=intensity&scale=zones` (distance per zone), `?from=2026-10-12&to=2026-10-18&groupBy=day&thenBy=intensity&scale=zones` (every day's effort bands in one call; a day's total is the sum of its rows), `?measure=avgIntensity&groupBy=month`, `?sessionId={id}&groupBy=intensity&scale=zones` (one session's effort split).

**Response:**
```json
{ "measure": "Distance", "groupBy": ["Stroke"], "totalDistance": 1600, "units": ["Metres"],
  "scale": { "id": "zones", "name": "Zones", "bands": [ { "key": "A0", "label": "A0", "min": 1, "max": 55 }, ... ] },
  "defaultEffort": 50, "assumedDistance": 100,
  "rows": [ { "keys": ["fly"], "value": 600 }, { "keys": ["free"], "value": 500 } ] }
```
`rows` reads in date order when grouped by time, and in band order (with `unspecified` last) when grouped by intensity - the `keys` are the band keys of the chosen scale, e.g. `"8"` on `tens` or `"Sub Max"` on `zones`. Otherwise rows are biggest first. `scale` is the effort scale the intensity keys belong to (the one named by `scale`, else the swimmer's saved one), so a response can be rendered without a second call. `defaultEffort` is the percent unspecified distance was counted at (`null` with `applyDefault=false`) and `assumedDistance` is how much distance that was, for flagging it in the UI. `units` is the unit every distance is in: yards and metres are added up in the swimmer's `displayUnit` (metres until chosen), so it is always a single unit. `value` is `null` when the measure does not apply (an average with no intensity). On a distance row, `assumed` is how much of that row's `value` had no stated effort and was counted at `defaultEffort`; it is left out when there was none, and its sum over all rows is `assumedDistance` (so a day's assumed distance is the sum over that day's rows). Example row: `{ "keys": ["2026-10-19", "A0"], "value": 1200, "assumed": 300 }`. `400` with `{ error }` for a question that cannot be answered (e.g. more than 2 `groupBy`, an unknown `scale`, or `scale=custom` with no custom scale saved).

### Effort scales
Intensity is always stored as a percent of maximum effort. An **effort scale** is a named set of ordered bands that together cover 1-100; it only decides how intensity is bucketed when grouped. Built in:
- `tens` - ten bands, keys `"1"` to `"10"` (a level is the percent rounded to the nearest ten). The default, and what clients read before percentages existed.
- `zones` - `A0` (1-55), `A1` (56-65), `A2` (66-72), `A3` (73-79), `TH` (80-85), `VO2` (86-89), `Sub Max` (90-97), `Max` (98-100).
- `custom` - the swimmer's own bands (see preferences).

How effort text becomes a percent is a fixed vocabulary shared with the conversion model: words (`easy` 20, `build` 75, `hard`/`fast` 80, `threshold` 83, `race pace` 88, `sub max` 90, `max`/`sprint` 100 ...), zone names (`A0` 40, `A1` 60, `A2` 70, `A3` 76, `TH` 83, `VO2` 88) and percentages (`80%` is 80). Text that is ambiguous ("easy/hard") or not in the vocabulary has no intensity.

### Custom metrics (home page)
Saved questions about training, answered by the same engine as `GET /api/sessions/metrics`. A swimmer keeps up to 12. Intensity bounds are percents of maximum effort, so a metric keeps its meaning if the swimmer changes their effort scale: for "TH and above" send the zone's lower edge (80 in the built-in `zones` scale) as `minPercent`. Distance with no stated effort counts at the swimmer's default effort, so an unstated set is left out of a high threshold. An IM part counts towards fly, back, breast and free.

**Definition:** `{ "name": "Fly at TH+ this week", "strokes": ["fly"], "modes": [], "minPercent": 80, "maxPercent": null, "measure": "distance" | "sessions" | "avgIntensity", "window": "last7Days" | "last30Days" | "thisWeek" | "thisMonth" | "allTime", "groupBy": "day" | "week" | "month" | null }`. `name` is required (1-60 characters); empty `strokes` or `modes` mean all.

- `GET /api/metrics/custom?today=yyyy-MM-dd[&include=previous]` - every metric with its current value, in the order added. `today` is the swimmer's own date, so "this week" (Monday start) follows their time zone. **Response:** `[ { "id", "name" (optional, `null` when the metric has none; being phased out, the client should title a metric from what it tracks), "measure", "window", "value", "series": [ { "keys": ["2026-10-12"], "value": 200 } ] | null, "units": ["Yards"], "assumedDistance": 0 } ]`. `series` is present only when the definition has a `groupBy`; periods with nothing swum are absent, so zero-fill on the client. `value` is `0` for a total over nothing and `null` for an average over nothing. Distances in yards and metres are added up in the swimmer's `displayUnit`, and `units` is that one unit. `include=previous` adds `"previous": { "value", "valueToDate" }` to each item: `value` is the metric over the whole period before (`thisWeek` the Monday-to-Sunday week before, `thisMonth` the calendar month before, `last7Days`/`last30Days` the 7/30 days before the current ones; `0`, or `null` for an average over no distance, when nothing was swum) and `valueToDate` the same metric over that period only up to the same point as `today` (last week from Monday through the same weekday; last month from the 1st through the same day of the month, clamped to its length). `valueToDate` is omitted for `last7Days` and `last30Days`, and `previous` is omitted for `allTime`. The previous figures use the metric's own filters and default effort, and are in the same `units` as `value`. Any other `include` value is a `400`.
- `GET /api/metrics/custom/{id}?today=YYYY-MM-DD[&window=...][&groupBy=...][&thenBy=intensity[&scale=tens|zones|custom]][&include=previous]` - one metric over a whole period, for stepping back and forward in time. `window` and `groupBy` override the saved ones for this request only; nothing is written. **Response:** an item of the list above plus `"range": { "from": "2026-10-12", "to": "2026-10-18" }`, the inclusive dates the window covered, and `window` echoing the one used. `thisWeek` is Monday to Sunday and `thisMonth` the calendar month, so `to` can be after `today`; `last7Days` and `last30Days` end on `today`; `allTime` runs from the first session (or `today` if there is none) to `today`, and counts only what was swum by then. Step back by sending an earlier `today`. `series` is `null` unless the saved definition or `groupBy` gives a grouping (`day`, `week` or `month`), and each bar's `avgIntensity` is that bar's own distance-weighted average. `thenBy=intensity` splits every bar into effort bands: each `series` row then has two keys, `[period, bandKey]`, in period then scale order, and the response adds `scale` (`{ id, name, bands: [ { key, label, min, max } ] }`, the whole scale, not just the bands present) and `defaultEffort` (the percent distance with no stated effort was counted at, which is also what `assumedDistance` measures). `scale` picks the bands, else the swimmer's saved scale. The metric's own strokes, modes and intensity bounds apply to every row. `thenBy` is ignored (one key, no `scale`) when the metric has no series or its measure is not `distance`. The response also carries `firstSessionDate` (`yyyy-MM-dd`, or `null` with no sessions): the date of the swimmer's earliest session whatever the period, for limiting how far back to step. `include=previous` adds `previous`: `{ "range", "value", "series", "units", "assumedDistance" }` for the period before (the anchor moves back 7 days for `thisWeek` and `last7Days`, 30 for `last30Days`, one calendar month for `thisMonth`), banded the same way and sharing the top-level `scale` and `defaultEffort`. `previous` is `null` without `include` and for `allTime`; any other `include` value is a `400`. `404` for a metric that is not the caller's. `400` with `{ error }` for a missing or unreadable `today` (before 2000, or more than a day ahead of the server's UTC date), an unknown `window` or `groupBy`, a `thenBy` other than `intensity`, an unknown `scale` (or `custom` with none saved), or a series that would have more than 366 bars (e.g. `allTime` by `day` over more than a year).
- `GET /api/metrics/custom/definitions` - `[ { "id", "position", "definition": { ... } } ]`, for editing.
- `POST /api/metrics/custom` - body: a definition. **Response:** `{ "id", "position", "definition" }`.
- `PUT /api/metrics/custom/{id}` - body: a definition. `404` for a metric that is not the caller's.
- `DELETE /api/metrics/custom/{id}` - `204`, or `404`.

`GET /api/metrics/custom` also returns `400` for a missing or unreadable `today`. `400` with `{ error }` on create and edit is for a name longer than 60 characters, the 12-metric limit, a `groupBy` other than day, week or month, an intensity bound outside 1-100, or a lowest intensity above the highest. The chat can also add one through the gated `add_custom_metric` tool.

### `GET /api/sessions/effort-scales`
**Response:** `{ "scales": [ { "id": "tens", "name": "1-10", "bands": [ { "key": "1", "label": "1", "min": 1, "max": 14 }, ... ] }, { "id": "zones", ... } ], "custom": { "id": "custom", "name": "Custom", "bands": [...] } | null, "selected": "tens", "defaultEffort": 50 }`. `selected` is the swimmer's saved scale.

### `GET /api/sessions/effort-scale`
The scale metrics use when a request names none, already resolved, plus the default effort. **Response:** `{ "selected": "zones", "scale": { "id": "zones", "name": "Zones", "bands": [ ... ] }, "custom": { "id": "custom", "name": "Custom", "bands": [...] } | null, "defaultEffort": 50 }`. `scale` is what a metrics response without a `scale` parameter reports; `custom` is the swimmer's own scale whether or not it is selected.

### `PUT /api/sessions/effort-scale`
**Body:** `{ "scale": "tens" | "zones" | "custom", "customBands"?: [ { "key", "label"?, "min", "max" } ] }`. `scale` is required; `customBands` saves the swimmer's own bands (the same rules as `customEffortScale` below) and is required the first time `scale` is `custom`. **Response:** as `GET`. `400` with `{ error }` for a missing or unknown `scale`, `custom` with no bands saved, or bands that are not a usable scale. `defaultEffort` is changed through `PUT /api/sessions/preferences`.

### `GET /api/sessions/preferences`
**Response:** `{ "defaultEffort": 50, "effortScale": "tens", "customEffortScale": [ { "key": "easy", "label": "Easy", "min": 1, "max": 60 }, ... ] | null, "displayUnit": "Metres", "descendTarget": 85 }`. `defaultEffort` is the swimmer's default effort as a percent (1-100); 50 until they choose one. Metrics count distance with no stated effort at this percent (see `applyDefault` on `GET /api/sessions/metrics`). `effortScale` is the scale metrics group intensity by when a request names none. `displayUnit` (`"Metres"` or `"Yards"`, `"Metres"` until chosen) is the unit the app shows distances in. It does not change the unit a session is stored or logged in, and is not applied to new sessions or to a single session's own distances. Session metrics (`GET /api/sessions/metrics` and custom metrics) are totalled in this unit, with yards and metres converted at 0.9144 m per yard; timed-swim metrics are not converted. `descendTarget` (percent, 1-100, 85 until chosen) is the effort a descend rises to when its board does not say where it ends; see descends under [Sessions](#sessions--apisessions). It is read when a session is saved, so changing it does not change sessions already saved.

### `PUT /api/sessions/preferences`
**Body:** any of `{ "defaultEffort": 60, "effortScale": "zones" | "tens" | "custom", "customEffortScale": [ { "key", "label"?, "min", "max" } ], "displayUnit": "Metres" | "Yards", "descendTarget": 85 }`. Only the fields sent change; `customEffortScale: []` removes the saved custom scale (and falls back to `tens` if it was selected). A custom scale needs 2-12 bands with unique keys (1-16 characters, not `unspecified`), listed in order, each starting one above the previous band's `max`, from 1 to 100. **Response:** the saved preferences. `400` with `{ error }` for a `defaultEffort` or `descendTarget` outside 1-100, an unknown `effortScale` or `displayUnit`, `effortScale: "custom"` with no custom scale, or bands that are not a usable scale.

---

## Timed swims — `/api/timed-swims`

How a swim went, as opposed to how much was swum: a time for a distance and stroke (the "event" is just `dist` + `stroke`, e.g. 25 free), logged like a set in a gym app with its start, finish, intensity and resistance gear. Usually logged during a practice (`sessionId` set, as a plain reference) and sometimes standalone, such as a race result. **Timed swims never count toward `/api/sessions/metrics`**; they have their own metrics (below).

Enums are accepted in any case on input and returned PascalCase (`Free`, `Scm`, `Push`).

### Logging through the chat
The AI can log timed swims with the gated `create_timed_swims` tool: 1 to 50 swims per call, all saved or none, after one approval card unless [auto-save](#auto-save) applies. They are always standalone (`sessionId` is `null`), and the rules under `POST` apply. When effort is described in words, the AI first reads the caller's wording with the read-only `get_effort_mappings` tool: the effort terms saved from swim-board interviews and the custom effort scale from preferences. A word naming a custom effort band is logged at the top of that band (its `defaultPercent`) unless the user gives a percent or says where in the band they were. The AI is told to ask, not estimate, when the word is in neither.

It can also find the caller's latest swims (`find_timed_swims`, newest logged first, at most 25, with an option for deleted ones), change only the named fields of one (`update_timed_swim`), and delete or restore them (`delete_timed_swims`, `restore_timed_swims`). An edit keeps every field it does not name, unlike `PUT`; changing the course does not convert distances. All of these act only on the caller's own swims, and all but finding are gated.

#### Practice defaults
To save follow-up questions (voice logging, say), the client may append a `<practice_defaults>` block to the `message` text of `POST /api/ai/conversations/messages` or `.../{conversationId}/messages`. There is no separate request field, and the server does not parse or check the block; the AI reads it.

```text
I did a 25m at submax with 55 stroke rate and 11.2 seconds

<practice_defaults>
Use these only for details I didn't say. What I say takes priority.
Today: 2026-12-01
Pool: scm
Stroke: free
Effort: easy=60, submax=90, max=100
Stroke rate: cycles per minute
</practice_defaults>
```

- Every line is optional. `Today` is the user's local date, `Pool` is `scy`, `scm` or `lcm`, and `Stroke rate` is `cycles per minute` or `arm strokes per minute`.
- The AI is told that what the user says wins, the newest block replaces earlier ones, and its `Effort` list comes before the saved wording. Anything still unknown is asked for.
- Send it with every new message, since older messages can be summarised. `/resolve` and `/answer` need only the user's own words.
- The block is stored as part of the message, so it comes back in chat history; hide it when displaying. Put the user's words first, because a new chat's temporary title is cut from the start of the message.

### `POST /api/timed-swims`
**Body:**
```json
{
  "sessionId": "guid|null",
  "performedOn": "yyyy-MM-dd",
  "course": "Scy | Scm | Lcm",
  "dist": 25,
  "stroke": "free | back | breast | fly | im",
  "mode": "swim | kick | pull",
  "seconds": 11.84,
  "intensity": 85,
  "startType": "Push | Dive",
  "finish": "Hand | Head | Feet",
  "strokeRateCyclesPerMinute": 56.5,
  "resistances": [
    { "kind": "Sponges", "count": 2 },
    { "kind": "Parachute", "widthCm": 30, "heightCm": 20 },
    { "kind": "DragSuit" },
    { "kind": "PowerTower", "weight": 25, "weightUnit": "Lbs" }
  ],
  "splits": [
    { "distanceFromStart": 12.5, "seconds": 5.6, "strokeRateCyclesPerMinute": 58 }
  ]
}
```
`sessionId`, `intensity`, `startType`, `finish`, `strokeRateCyclesPerMinute`, `resistances` and `splits` are optional.

- `startType` defaults to `Dive` and `finish` to `Hand` when left out or sent as `null`. The two default independently, and every swim has both.

- `sessionId`, when sent, must be one of the caller's own sessions; otherwise the request is a `400` with `{ error, problems }` and nothing is saved. If that session is later deleted the swim is kept and its `sessionId` becomes `null`.
- `stroke` and `mode` are required and have no default. They take only the values above: sessions also allow the `choice` stroke and the `drill` and `scull` modes, but timed swims do not.
- `seconds` is the whole swim's time and is always required; splits are extra detail on top of it.
- `intensity` is the effort as a percent of maximum: a whole number from 1 to 100, or `null` when left out. The server saves it exactly as sent, with no default and no mapping, so the client turns its own effort terms into the percent. A swim's identity is the combination of stroke, distance, intensity, start, finish and resistance; there is no separate label.
- A split is a checkpoint before the finish, so `distanceFromStart` must be below `dist`. The finish time is `seconds`, not a split.
- `strokeRateCyclesPerMinute` counts full stroke cycles, not individual arm strokes. The top-level one is the whole swim's rate: a number above 0, saved exactly as sent, or `null` when left out. It is never worked out from the splits' own rates, which are separate, optional whole numbers.
- `resistances` lists the gear used. A swim can carry several kinds at once, but **each kind only once**.

| `kind` | Fields (all required) |
|---|---|
| `Sponges` | `count`, a whole number |
| `Parachute` | `widthCm`, `heightCm` |
| `DragSuit` | none |
| `PowerTower` | `weight`, and `weightUnit` (`Kg | Lbs`) |

Numbers must be above 0. `widthCm`, `heightCm` and `weight` take at most 2 decimal places and at most 999999.99. A field a kind does not use (a `count` on `DragSuit`) is rejected. A parachute is sent as its dimensions, not as a saved size's id (see Saved parachute sizes below).

**Validation (400):** a `stroke` and `mode` from the lists above, `dist >= 1` with at most 2 decimal places, `seconds > 0`, `intensity` from 1 to 100 when sent, a top-level `strokeRateCyclesPerMinute` above 0 when sent, the resistance rules above, and splits strictly increasing in both distance and seconds, finish before `dist` and `seconds`, with a rate above 0.

**Response:** `TimedSwimResponse`. `400` with `{ error, problems }` listing everything to fix; nothing is saved.

### `PUT /api/timed-swims/{id}`
Replaces the swim with the body, which has the same shape as `POST`. A `startType` or `finish` left out or sent as `null` is set to its default (`Dive`, `Hand`), **not** kept from the stored swim, so send both to keep other values. An `intensity` or top-level `strokeRateCyclesPerMinute` left out or sent as `null` clears the stored one. The id, owner and `createdAt` are kept, and the resistances are replaced as a whole. `404` if it is not the caller's; `400` as for `POST`, in which case nothing changes.

### `DELETE /api/timed-swims/{id}`
`204`, or `404` if it is not the caller's or is already deleted. The swim disappears from every list, read and metric, but is kept and can be restored through the chat (there is no restore endpoint). Deleted swims are not purged on a schedule; deleting the account erases them.

### `GET /api/timed-swims`
Fastest first. All parameters optional; repeat a parameter for several values (`strokes=free&strokes=fly`).

| Parameter | Meaning |
|---|---|
| `sessionId` | Only swims logged against this session |
| `from`, `to` | Date range (yyyy-MM-dd), inclusive |
| `distances` | Exact distances, e.g. `distances=25&distances=12.5` |
| `strokes` | `free | back | breast | fly | im | choice` |
| `minPercent`, `maxPercent` | Bounds on intensity, 1-100. Swims with no intensity are left out when either is set |
| `minIntensity`, `maxIntensity` | The earlier 1-10 bounds (a level covers the percents of its tens band); `minPercent`/`maxPercent` win when both are sent |
| `startTypes` | `Push | Dive` |
| `resistanceKinds` | Swims with any of these kinds of gear: `Sponges | Parachute | DragSuit | PowerTower` |
| `hasResistance` | `true` for swims with gear, `false` for without |

Examples: `?strokes=free&distances=25` (25 free times, best first), `?hasResistance=false&startTypes=Dive` (unresisted dive starts).

The list is not paginated.

**Response:** array of `TimedSwimResponse`.

### `GET /api/timed-swims/{id}`
**Response:** `TimedSwimResponse`. `404` if it is not the caller's.

### `GET /api/timed-swims/metrics`
Filter, group and measure timed swims. This is separate from `/api/sessions/metrics`, which only ever sees session volume.

| Parameter | Meaning |
|---|---|
| `from`, `to` | Date range (yyyy-MM-dd), inclusive |
| `distances`, `strokes`, `modes`, `courses`, `startTypes`, `finishes`, `resistanceKinds`, `hasResistance` | The same filters as the list, plus `modes` (`swim | kick | pull | drill | scull`), `courses` (`Scy | Scm | Lcm`) and `finishes` (`Hand | Head | Feet`) |
| `minPercent`, `maxPercent`, `minIntensity`, `maxIntensity` | Bounds on intensity, as in the list |
| `scale` | `tens`, `zones` or `custom`: how `groupBy=intensity` buckets intensity. Omit it to use the swimmer's saved scale |
| `groupBy` | Up to 2 of `stroke | mode | distance | course | startType | finish | intensity | resistanceKind | day | week | month` |
| `thenBy` | A second dimension, for a request with exactly one `groupBy` |
| `measure` | `count` (default), `bestTime` (fastest, in seconds), `avgTime` (mean seconds) or `avgIntensity` (mean percent of the swims that have one) |

A swim with several kinds of gear counts under each kind when grouping by `resistanceKind`; a swim with none counts under `none`. Every swim has a start and a finish (see the defaults under `POST`), so grouping by `startType` or `finish` has no `unspecified` group. Time measures only compare like with like, so group by `distance` and `stroke` (or filter to one event); when a time measure mixes events the response has `mixedEvents: true`.

Examples: `?distances=25&strokes=free&groupBy=startType&measure=bestTime` (best 25 free by start), `?distances=50&strokes=free&groupBy=resistanceKind&measure=avgTime` (average 50 free time by gear), `?groupBy=distance&thenBy=stroke&measure=bestTime` (personal bests), `?groupBy=month&measure=count`.

**Response:**
```json
{ "measure": "BestTime", "groupBy": ["StartType"], "totalSwims": 3, "units": ["Metres"],
  "scale": { "id": "tens", "name": "Tens", "bands": [ ... ] }, "mixedEvents": false,
  "rows": [ { "keys": ["dive"], "value": 11.9 }, { "keys": ["push"], "value": 13.8 } ] }
```
`rows` reads in order when grouped by time, distance or intensity; otherwise biggest first for counts and fastest first for times. `units` lists every distance unit present; more than one means metres and yards are mixed and nothing is converted. `400` with `{ error }` for a question that cannot be answered (more than 2 `groupBy`, an unknown `scale`, `from` after `to`).

### `TimedSwimResponse` shape
```json
{
  "id": "guid",
  "sessionId": "guid|null",
  "performedOn": "yyyy-MM-dd",
  "course": "Scy | Scm | Lcm",
  "unit": "Yards | Metres",
  "dist": 25,
  "stroke": "Free",
  "mode": "Swim",
  "seconds": 11.84,
  "intensity": 100,
  "startType": "Push | Dive",
  "finish": "Hand | Head | Feet",
  "resistances": [
    { "kind": "Sponges", "count": 2, "widthCm": null, "heightCm": null, "weight": null, "weightUnit": null, "weightKg": null, "areaCm2": null },
    { "kind": "Parachute", "count": null, "widthCm": 30, "heightCm": 20, "weight": null, "weightUnit": null, "weightKg": null, "areaCm2": 600 },
    { "kind": "DragSuit", "count": null, "widthCm": null, "heightCm": null, "weight": null, "weightUnit": null, "weightKg": null, "areaCm2": null },
    { "kind": "PowerTower", "count": null, "widthCm": null, "heightCm": null, "weight": 25, "weightUnit": "Lbs", "weightKg": 11.34, "areaCm2": null }
  ],
  "splits": [{ "distanceFromStart": 12.5, "seconds": 5.6, "strokeRateCyclesPerMinute": 58 }],
  "strokeRateCyclesPerMinute": 58.0,
  "createdAt": "ISO-8601 timestamp"
}
```
`startType` and `finish` are never `null`. `unit` is derived from `course` (yards for `Scy`). `resistances` is an empty array when there was none, `areaCm2` is derived for a parachute, and `weightKg` is derived for a power tower (`weight` in kilograms, 1 lb = 0.45359237 kg, rounded to 2 decimal places). `weight` and `weightUnit` come back as they were entered. `areaCm2` and `weightKg` are ignored if sent. The top-level `strokeRateCyclesPerMinute` is the value last sent, or `null`. Swims saved before it became client-set keep the average of their splits' rates until edited.

### Saved parachute sizes — `/api/timed-swims/parachute-sizes`
The caller's own named parachute sizes, to pick from when logging. A swim does **not** reference a size: send the chosen size's `widthCm` and `heightCm` in the swim's `Parachute` resistance. Editing or deleting a size therefore never changes a logged swim.

| Call | Body | Response |
|---|---|---|
| `GET /api/timed-swims/parachute-sizes` | | Array of sizes, by name ignoring case |
| `POST /api/timed-swims/parachute-sizes` | `{ "name": "Small", "widthCm": 30, "heightCm": 20 }` | The saved size |
| `PUT /api/timed-swims/parachute-sizes/{id}` | The same shape; replaces the size | The updated size, or `404` |
| `DELETE /api/timed-swims/parachute-sizes/{id}` | | `204`, or `404` |

A size is `{ "id": "guid", "name": "Small", "widthCm": 30, "heightCm": 20, "areaCm2": 600 }`.

`name` is trimmed, required, at most 40 characters and unique among the caller's sizes ignoring case. `widthCm` and `heightCm` are above 0, at most 999999.99, with at most 2 decimal places. A swimmer can save up to 20. A broken rule is a `400` with `{ error, problems }`. An id that is not the caller's is a `404`.

### Breaking changes to strokes and modes
- `POST` and `PUT` now require `stroke` and `mode`. Leaving one out used to save the swim as `Free` or `Swim`; it is now a `400` with `{ error, problems }`.
- The `Choice` stroke and the `Drill` and `Scull` modes are rejected with a `400`, as is a number that matches no stroke or mode. Sessions are unchanged.
- Swims already logged with `Choice`, `Drill` or `Scull` are kept unchanged: they still read, filter and count in metrics, but a `PUT` must change them to an allowed value.

### Breaking changes to resistances
- The kinds are now `Sponges`, `Parachute`, `DragSuit` and `PowerTower`. `StretchCord`, `WeightedBelt`, `DragBucket` and `Other` are rejected with a `400`.
- `note`, `lengthCm` and `tensionLevel` are gone from requests and responses. Like any unknown field, they are ignored if sent.
- `weightKg` is now response-only; send `weight` and `weightUnit`.
- A kind can be listed only once per swim. A swim logged earlier with a repeat still reads, but an edit must remove it.
- Stored gear of a removed kind was **permanently deleted**, along with every note. The swims were kept, so one with no other gear now counts as unresisted.

### Start and finish defaults
`startType` and `finish` used to be nullable. They now default to `Dive` and `Hand`, and swims logged earlier without them were updated to those values. They can no longer be told apart from swims logged as `Dive` or `Hand`.

### Breaking change: effort text removed
- `effort` is gone from the request and response. Send `intensity` instead.
- `effort` is ignored if sent, like any unknown field. A client that still sends only `effort` saves a swim with no intensity, and its `PUT` clears the stored one.
- Intensity values already stored were kept. The old effort text was **permanently deleted**.
- Your saved effort terms and `defaultEffort` do not apply to timed swims. Sessions still map effort text as before.

### Breaking changes from the first version
`includeInMetrics` is gone from the request and response, and so is its effect on `/api/sessions/metrics`. The free-text `resistance: { type, load }` is replaced by `resistances`; the old wording of swims logged earlier was later deleted with `Other` (see above). The `resistanceTypes` list filter is now `resistanceKinds`.

---

## Profile & onboarding — `/api/profile`

Onboarding progress is tracked server-side so a user who closes the app can resume. On launch call `GET /api/profile/onboarding`: if `status` is `Completed`, go straight into the app, otherwise resume at `resumeStep`. A profile is created on first call (the AddAiConsent migration reset every pre-launch user to `AiConsent`).

Steps, in order: `AiConsent` → `FirstSession` → `ReviewWorkout` → `ProTrial` → `Completed`. Only `ProTrial` can be skipped. Splash and OTP sign-in are not steps.

### `GET /api/profile`
**Response:** `{ "onboardingCompleted": bool, "remindersEnabled": bool, "reminderLeadMinutes": 60, "proTrial": { "endsAt": "datetime", "daysRemaining": 21 } | null, "aiConsent": { "version": "2026-11-01", "at": "datetime" } | null }`

`aiConsent` is null when no consent is held (never given, or withdrawn); it is the place to check consent. The onboarding status carries the same field.

### `GET /api/profile/onboarding`
**Response:**
```json
{
  "status": "InProgress | Completed",
  "currentStep": "AiConsent",
  "resumeStep": "AiConsent",
  "completedSteps": [],
  "firstSessionPath": "Upload | Sample | null",
  "proTrial": { "endsAt": "datetime", "daysRemaining": 21 },
  "aiConsent": { "version": "2026-11-01", "at": "datetime" }
}
```
`proTrial` is null until onboarding completes; the 21-day Pro trial starts then.

### `PUT /api/profile/onboarding/first-session`
Records which branch the user picked for the first session: `{ "path": "Upload" | "Sample" }`. **Response:** onboarding status.

### `POST /api/profile/onboarding/steps/{step}/complete`
Marks the current step done and advances. Completing a step the user is already past is a no-op; completing one ahead of the current step returns `409`. `FirstSession` needs a chosen path, otherwise `400`. Completing `ProTrial` finishes onboarding. **Response:** onboarding status.

`AiConsent` takes a body, `{ "version": "2026-11-01" }`: the id of the consent wording shown (stored as given, 1–50 characters; no quotes or backslashes). A missing or empty `version` returns `400 { "error": "..." }` and the step stays. Completing it records the version and time and advances; re-completing keeps the first time. No other step reads a body.

### `POST /api/profile/onboarding/steps/{step}/skip`
Only valid for `ProTrial` (`400` otherwise); `AiConsent` cannot be skipped. **Response:** onboarding status.

### `PUT /api/profile/ai-consent`
Body `{ "version": "2026-11-01" }`. Records consent outside onboarding (users who finished or passed `AiConsent` before consent existed, or who withdrew). Does not move onboarding. Sending the version already held keeps the original time; a different version replaces it. Missing or empty `version` → `400`. **Response:** `{ "version": "...", "at": "datetime" }`.

### `DELETE /api/profile/ai-consent`
Withdraws consent (`204`, also when none was held). Onboarding does not move. The AI endpoints refuse the user again until consent is given.

### AI consent guard
These return **`403 { "error": "AI consent required", "code": "ai_consent_required" }`** when the user holds no consent, before any stream starts: `POST /api/ai/conversations/messages`, `POST /api/ai/conversations/{id}/messages`, and `POST /api/ai/tool-requests/{id}/resolve`, `/answer` and `/cancel` (each resumes the AI turn). Image upload/confirm/delete, listing, history and usage do not call the provider and are not guarded.

### `PUT /api/profile/notification-preferences`
**Body:** `{ "remindersEnabled": true, "reminderLeadMinutes": 60 }` - lead time must be 5-1440. **Response:** profile (as `GET /api/profile`).

---

## Account — `/api/account`

Deleting an account is two calls, so a stray request can never delete anything. Deletion is permanent: it removes the user's sessions, timed swims, saved parachute sizes, chats and uploaded images, profile, subscription record, analytics events and their sign-in. It does **not** cancel an App Store or Google Play subscription - tell the user to cancel it in their store settings.

### `POST /api/account/deletion`
Starts a deletion; nothing is deleted yet. The user must have signed in (phone OTP) within the last 5 minutes.
**Response:** `{ "confirmationToken": "...", "expiresAt": "..." }` - the token is valid for 10 minutes and only for this user.
- `403 { "error": "reauthentication_required" }` - the sign-in is too old. Run phone OTP again, then retry.

### `POST /api/account/deletion/confirm`
**Body:** `{ "confirmationToken": "..." }`. Deletes the account.
- `204 No Content` - deleted. The app must now discard its session and call `Purchases.logOut()`; the old access token is refused (`401`) from here on.
- `400 Bad Request` - the token is invalid, expired or was issued to someone else. Start again from the first call.
- A `5xx` means it stopped part way. Nothing is lost by retrying with the same token (until it expires) - every step is safe to repeat.

---

## Not planned: launch bootstrap

A single `GET /api/bootstrap` (onboarding, custom metrics, conversations, entitlement, effort scale) was assessed and held back. It would save about 4 requests but couples five features' response shapes and release cadence to one endpoint. Revisit after profiling the current launch; first confirm the host serves HTTP/2 and consider enabling response compression for month views.

---

## Notes

- `DayOfWeek`, `SessionType`, `EffortZone` are enums — check the actual enum definitions in `src/Features/*/Domain/Models/` for their exact member names before relying on the examples above.
- A 500 response generally means an app-layer exception (e.g. not-found/access-denied cases) is leaking uncaught rather than being mapped to a proper status code — this is a known gap, not necessarily a client-side mistake.
