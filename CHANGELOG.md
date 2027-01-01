# Changelog

## 2.0.46

- `VllmQwen3NextChatClient` / `VllmQwen4ChatClient`: omit non-standard `format` and `extra_body.structured_outputs` when sending structured output (`response_format`) to Aliyun/DashScope Chat Completions endpoints, and ignore `ReasoningEffort` for `qwen3.8*` when `ThinkingEnabled` is `false`.
- `VllmGemini3ChatClient`: recognize explicit Google OpenAI-compatible endpoints (`/v1beta/openai`, `/chat/completions`), send standard OpenAI `response_format` and top-level `temperature` / `top_p` / `max_tokens` (removing Ollama-style `format` / `options`), and map `VllmChatOptions` thinking/reasoning and `MaxOutputTokens` across both native and OpenAI-compatible modes.
- `VllmClaudeChatClient`: omit non-standard `format` and `extra_body.structured_outputs` when sending structured output (`response_format`) in Chat Completions mode, while keeping native `AnthropicMessages` mode unchanged.

## 2.0.45

- Keep Chat Completions text streaming after citations such as `[1]` and Markdown links when tools are available. Preserve split brackets and continue parsing bare JSON tool calls, including arrays of objects.

## 2.0.44

- Fix `VllmBaseChatClient` Responses API streaming and non-streaming compatibility:
  - Handle `response.reasoning_text.delta` in streaming (alongside `response.reasoning_summary_text.delta`) and `output[].content[].type == "reasoning_text"` in non-streaming (when `summary` is empty), fixing silent/missing reasoning streams on vLLM Qwen4 and Aliyun DashScope / Bailian.
  - Handle `response.incomplete` (emit usage and `ChatFinishReason.Length`) and `response.failed` / `error` events with structured provider error messages.
  - Skip W3C SSE metadata lines (`id:`, `retry:`, `event:`, comments) across all SSE streaming loops in `VllmBaseChatClient`, fixing `JsonException` on Bailian / DashScope Responses streams.
  - Omit `structured_outputs` in `ToVllmResponsesRequest` when `text.format` is set (fixing HTTP 400 conflict on vLLM Responses endpoints) and forward `chat_template_kwargs`, `enable_thinking`, `preserve_thinking`, and `reasoning.effort`.
- Extend `VllmQwen3NextChatClient` for Qwen4 (`qwen4*`) while preserving full backward compatibility for existing Qwen3 / Qwen3-Next / Qwen3-VL / Qwen3.5 / Qwen3.6 / Qwen3.8 models, and add `VllmQwen4ChatClient` for custom model aliases (e.g. `Qwen-local`).
- Verified with offline unit tests, NativeAOT smoke tests, and live testing against both vLLM `Qwen-local` (`Qwen4-35B-A3B-FP8`) and Aliyun Bailian `qwen4-35b-a3b`.

## 2.0.43

- Fix `VllmBaseChatClient.ToVllmResponsesRequest(...)` to map `ChatOptions.ResponseFormat` onto OpenAI Responses API's standard `text.format` (`{"type":"json_object"}` or flattened `{"type":"json_schema","name","description","schema","strict"}`) instead of emitting Chat Completions' top-level `response_format`.
- Fixes HTTP 400 `Unknown parameter: 'response_format'. Expects 'text.format' instead of 'response_format'` on strict OpenAI Responses API providers (such as Alibaba Cloud DashScope / Bailian) across non-OpenAI clients including `VllmQwen3NextChatClient`.
- Verified with offline serialization tests (streaming and non-streaming) and NativeAOT smoke tests.

## 2.0.40

- Fix multimodal `ContentParts` serialization in `VllmApiMode.Responses` and `VllmApiMode.AnthropicMessages` (affecting `VllmQwen3NextChatClient` and other clients populating `ContentParts`).
  - Previously, `VllmBaseChatClient` read `AdapterText` (which JSON-serialized `ContentParts` as a plain string) for `Responses` and `AnthropicMessages`, causing large base64 image payloads to be tokenized as text and overflow the model context window.
  - `ToVllmResponsesMessageContent` now maps `ContentParts` directly into structured `input_text` and `input_image` parts, and `VllmResponsesImageContentPart` now includes `detail: "auto"` as required by `ResponseInputImageParam`.
  - `ToVllmAnthropicMessages` now maps `ContentParts` into structured Anthropic `text` and `image` blocks (preserving `media_type` for `data:` URIs and mapping remote URLs to `source.type = "url"`), while system prompts extract plain text instead of serialized JSON parts.
- Verified with offline serialization tests across streaming and non-streaming modes and live against a vLLM `qwen3.8-27b-fp8` endpoint in both `Responses` and `ChatCompletions` modes.

## 2.0.39

- Fix `VllmOpenAiGptClient` in Responses mode against hosts other than `api.openai.com` (OpenRouter and similar gateways).
  The client added the Chat Completions reasoning flags (`reasoning`, `include_reasoning`, `enable_reasoning`,
  `stream_reasoning`, all booleans) to every request; a Responses request carries them at the top level, where
  `reasoning` must be an object, so the gateway answered 400 "expected object, received boolean" and no request could
  succeed. They are no longer sent in Responses mode; `ThinkingEnabled` and `OpenAiGptChatOptions.ReasoningLevel` still
  send the `reasoning` object.
- Structured output in Responses mode now uses `text.format` on every host, not only `api.openai.com`, and the vLLM-only
  `structured_outputs` is not sent with it. A gateway that forwards to OpenAI rejects `response_format` there.
- Verified live through OpenRouter with `openai/gpt-5-nano`: a tool round trip (streaming and not), thinking enabled,
  JSON object and JSON schema output. Chat Completions requests are unchanged.

## 2.0.38

- Add an opt-in to keep sending tool definitions under `ChatToolMode.None`. Set
  `ChatOptions.AdditionalProperties["tools.keep_when_none"]` (`VllmToolDeclarations.KeepWhenToolModeNoneKey`) to `true`
  and the request carries the same `tools` as before together with `tool_choice: "none"`. By default a `None` request
  sends no `tools`; providers render tool definitions ahead of the conversation, so a turn that drops them misses the
  provider's prompt cache for everything sent so far.
- A missing key, `null` or `false` leaves requests unchanged. Any other value is rejected before a request is sent, and
  the key itself is never sent. Applies to Chat Completions, Responses and Anthropic Messages requests built by
  `VllmBaseChatClient`; clients with their own tool builders (Qwq, Gemma, Gemini 3) are unchanged. Tool calls written as
  text are still not parsed under `None`.

## 2.0.37

- Structured output against OpenAI's own API (`VllmOpenAiGptClient`, `api.openai.com`). In Responses mode the format was sent as the
  Chat Completions `response_format`, which the Responses API rejects ("moved to `text.format`"); it is now sent as `text.format`
  (`json_object`, or `json_schema` with `name`, `description`, `schema`, `strict`). In both modes the vLLM-only `extra_body`
  (`structured_outputs`) and the Ollama-style `format` are no longer sent to that host.
- Verified live against `gpt-6.1-terra` with a JSON schema, in Chat Completions and in Responses.

## 2.0.36

- Fix `VllmOpenAiGptClient` against OpenAI's own API (`api.openai.com`). It used to add OpenRouter/vLLM-style fields
  (a nested `options` object, `reasoning`, `include_reasoning`, `enable_reasoning`, `stream_reasoning`) that OpenAI answers
  with `400 unknown_parameter`, so no request could succeed. For that host the request now carries only fields the official
  Chat Completions / Responses API defines: top-level `temperature`, `top_p`, `max_completion_tokens`
  (`max_output_tokens` for Responses) and, when asked for, `reasoning_effort` (Chat Completions) or `reasoning.effort`
  (Responses). Other hosts (OpenRouter, vLLM, ...) keep their existing request shape.
- Reasoning effort on the official API: an explicit `VllmChatOptions.ReasoningEffort` or `OpenAiGptChatOptions.ReasoningLevel`
  is sent as given. `VllmChatOptions.ThinkingEnabled = false` is sent as effort `none` for GPT-5/6 models (not `-pro`, not
  o-series, which do not accept `none`). On `/chat/completions` with function tools and no explicit choice the client also
  sends `none`, because the API refuses tools there with any reasoning effort.
- GPT-5/6 and o-series models refuse `temperature` / `top_p` while they reason, so those two fields are not sent unless the
  effort is `none`.
- Verified live against `gpt-6.1-terra` (Chat Completions and Responses, streaming, with a function tool) and
  `gemini-3.8-flash` (native endpoint). Both live checks are env-gated (`VLLM_LIVE_OPENAI=1` + `OPENAI_API_KEY`,
  `VLLM_LIVE_GEMINI=1` + `GEMINI_API_KEY`) and do nothing otherwise.

## 2.0.35

- Add opt-in tool-level `strict`. Set
  `AIFunction.AdditionalProperties["strictJsonSchema"]` to `true` or `false`
  (the same key Microsoft.Extensions.AI.OpenAI reads) and the flag is sent on
  the tool definition: `tools[].function.strict` for Chat Completions,
  `tools[].strict` for Responses and Anthropic Messages. When the key is absent
  or not a boolean, `strict` is omitted and requests are unchanged.
- This only forwards the flag. Whether the schema is enforced depends on the
  backend (for vLLM `tool_choice="auto"`, on its strict-tool-calling setting),
  and the caller must supply an OpenAI-strict-compatible schema
  (`additionalProperties: false`, every property in `required`). Older vLLM
  versions rejected the `strict` field, so leave it unset for those backends.
- Clients with their own tool builders (Qwq, Gemma, Gemini 3) are not changed.

## 2.0.34

- In `VllmGlmChatClient` Chat Completions, map `ThinkingEnabled=false` to
  enabled thinking with `reasoning_effort=low` for exact GLM-5.3-Flash model
  IDs, including the optional `ZHIPU/` prefix and per-call model overrides.
  This is low-effort reasoning, not a guarantee of zero reasoning tokens.
- Preserve explicit `low`, `high`, or `max` effort when thinking is enabled;
  reject unsupported non-empty effort values before sending HTTP. Keep older
  model behavior and caller-owned options unchanged.
- Add offline request coverage for streaming, tools, history replay, model
  overrides, and repeated calls. Include these tests in build and release CI.

## 2.0.33

- Add an explicit, opt-in Anthropic prompt-cache setting for the native
  Messages mode: put `new VllmAnthropicCacheControl("5m")` (or `"1h"`, or no
  ttl) in `ChatOptions.AdditionalProperties["anthropic.cache_control"]` and the
  request carries a top-level `cache_control`. Caching is never enabled by
  default; a missing key keeps the request unchanged and `null` switches it
  off. Any other value type, and a non-null setting with another API mode, is
  rejected before HTTP.
- Unify provider usage metering across Chat Completions, Responses and
  Anthropic Messages (streaming and non-streaming), shared with Sonnet 5.5.
  Missing counters stay `null` instead of becoming zero, explicit zeros are
  kept, cache read/creation (and 5m/1h) counters are preserved in
  `UsageDetails.AdditionalCounts`, and invalid counters raise
  `InvalidOperationException("Invalid provider usage counters.")`.
- **Behavior change:** for every Anthropic Messages client,
  `InputTokenCount` is now uncached + cache read + cache creation (the old
  value was the raw `input_tokens` only). The raw value is still available as
  `AdditionalCounts["input_tokens"]`. Responses that return no cache fields are
  numerically unchanged. For Sonnet 5.5 a missing counter is now `null` where it
  used to default to 0; complete responses are unchanged.
- Chat Completions and Responses keep the provider's total input unchanged and
  expose `prompt_tokens_details.cached_tokens` /
  `input_tokens_details.cached_tokens` (plus the alias `cached_input_tokens`)
  only in `AdditionalCounts`; they are never added again.
- Streaming emits exactly one usage update per normally completed response
  (the same `UsageDetails` in a single `UsageContent` and in
  `UsageChatResponseUpdate.Usage`), before the finish update. A stream that
  ends without its termination marker still emits its known finish update but
  no usage. `VllmClaudeChatClient` Chat Completions responses and the other
  clients that parse Chat Completions usage themselves use the same rules.
- Add offline wire, public-interface and NativeAOT regression coverage.

## 2.0.32

- Adapt the existing JSON Schema response-format interface to JSON Object in
  `VllmDeepseekV4ChatClient` for exact `deepseek-v4.1-flash-1017`, including
  effective model overrides. Preserve schema instructions, tool schemas,
  caller-owned inputs and derived options.
- Map each protocol to its own JSON Object field and expose the weaker
  provider guarantee through response/update metadata. No additional model
  calls, retries, or automatic protocol changes.
- Reject known incompatible root schemas and explicit output-format
  extension conflicts before HTTP. Keep other clients/model IDs unchanged.
- Add offline wire, public-interface and NativeAOT regression coverage.

Earlier release notes are retained in README.md.
