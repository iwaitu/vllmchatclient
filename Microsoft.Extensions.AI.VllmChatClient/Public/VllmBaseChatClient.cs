using Microsoft.Shared.Diagnostics;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace Microsoft.Extensions.AI
{
    public class VllmBaseChatClient : IChatClient
    {
        private static readonly JsonElement _schemalessJsonResponseFormatValue = JsonDocument.Parse("\"json\"").RootElement;
        private static readonly ConcurrentDictionary<string, (SkillCatalog? catalog, DateTime timestamp)> _skillCatalogCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly ChatClientMetadata _metadata;
        private readonly string _apiChatEndpoint;
        private readonly VllmApiMode _apiMode;
        private readonly VllmCompatibleEndpointProfile? _profile;
        private readonly HttpClient _httpClient;
        private JsonSerializerOptions _toolCallJsonSerializerOptions = AIJsonUtilities.DefaultOptions;

        private sealed record SkillCatalog(string Instruction, SkillManifest[] Skills);

        private sealed record SkillManifest(string Name, string Description, string FileName, string RelativePath, string FullPath);

        public VllmBaseChatClient(
            string endpoint,
            string? token,
            string? modelId,
            HttpClient? httpClient,
            VllmApiMode apiMode = VllmApiMode.ChatCompletions,
            VllmCompatibleEndpointProfile? profile = null)
        {
            _ = Throw.IfNull(endpoint);
            if (modelId is not null)
            {
                _ = Throw.IfNullOrWhitespace(modelId);
            }

            _apiChatEndpoint = endpoint ?? "http://localhost:8000/{0}/{1}";
            _apiMode = apiMode;
            _profile = profile;
            _httpClient = httpClient ?? VllmUtilities.SharedClient;
            ApplyAuthenticationHeaders(token, apiMode, profile);
            ApplyDefaultHeaders(profile);

            _metadata = new(profile?.ProviderName ?? "vllm", new Uri(_apiChatEndpoint), modelId);
        }

        private void ApplyAuthenticationHeaders(string? token, VllmApiMode apiMode, VllmCompatibleEndpointProfile? profile)
        {
            if (string.IsNullOrWhiteSpace(token))
            {
                _httpClient.DefaultRequestHeaders.Authorization = null;
                var tokenHeaderNameToClear = profile?.TokenHeaderName;
                if (string.IsNullOrWhiteSpace(tokenHeaderNameToClear) && apiMode == VllmApiMode.AnthropicMessages)
                {
                    tokenHeaderNameToClear = "x-api-key";
                }

                if (!string.IsNullOrWhiteSpace(tokenHeaderNameToClear) &&
                    !string.Equals(tokenHeaderNameToClear, "Authorization", StringComparison.OrdinalIgnoreCase))
                {
                    _httpClient.DefaultRequestHeaders.Remove(tokenHeaderNameToClear);
                }

                return;
            }

            var tokenHeaderName = profile?.TokenHeaderName;
            if (string.IsNullOrWhiteSpace(tokenHeaderName) && apiMode == VllmApiMode.AnthropicMessages)
            {
                tokenHeaderName = "x-api-key";
            }

            if (string.IsNullOrWhiteSpace(tokenHeaderName) ||
                string.Equals(tokenHeaderName, "Authorization", StringComparison.OrdinalIgnoreCase))
            {
                _httpClient.DefaultRequestHeaders.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue(profile?.TokenHeaderScheme ?? "Bearer", token);
                return;
            }

            _httpClient.DefaultRequestHeaders.Authorization = null;
            _httpClient.DefaultRequestHeaders.Remove(tokenHeaderName);
            _httpClient.DefaultRequestHeaders.Add(tokenHeaderName, token);
        }

        private void ApplyDefaultHeaders(VllmCompatibleEndpointProfile? profile)
        {
            if (_apiMode == VllmApiMode.AnthropicMessages && profile is null)
            {
                _httpClient.DefaultRequestHeaders.Remove("anthropic-version");
                _httpClient.DefaultRequestHeaders.Add("anthropic-version", "2023-06-01");
                return;
            }

            if (profile?.DefaultHeaders is not { Count: > 0 } headers)
            {
                return;
            }

            foreach (var header in headers)
            {
                _httpClient.DefaultRequestHeaders.Remove(header.Key);
                _httpClient.DefaultRequestHeaders.Add(header.Key, header.Value);
            }
        }

        protected ChatClientMetadata Metadata => _metadata;

        protected string ApiChatEndpoint => _apiChatEndpoint;

        protected HttpClient HttpClient => _httpClient;

        protected VllmApiMode ApiMode => _apiMode;

        protected virtual string ProviderName => _profile?.ProviderName ?? "vllm";

        internal virtual ChatResponseUpdate? HandleStreamingReasoningContent(Delta delta, string responseId, string modelId)
        {
            if (delta.ReasoningContent != null)
            {
                return BuildTextUpdate(responseId, delta.ReasoningContent, true);
            }

            if (!string.IsNullOrEmpty(delta.Reasoning))
            {
                return BuildTextUpdate(responseId, delta.Reasoning, true);
            }

            if (delta.ReasoningDetails?.FirstOrDefault(x => x.Type == "reasoning.text") is { } detail && !string.IsNullOrEmpty(detail.Text))
            {
                // Streaming delta for reasoning details might come piece by piece in Text property
                return BuildTextUpdate(responseId, detail.Text, true);
            }

            return null;
        }

        /// <summary>
        /// Whether to enable legacy text-based tool-call parsing fallback, e.g. &lt;tool_call&gt;...&lt;/tool_call&gt;.
        /// Default is false to prefer standard OpenAI-compatible tool_calls fields.
        /// </summary>
        protected virtual bool EnableLegacyToolCallTextFallback(ChatOptions? options)
            => options is VllmChatOptions vllmOptions && vllmOptions.EnableLegacyToolCallTextFallback;

        public JsonSerializerOptions ToolCallJsonSerializerOptions
        {
            get => _toolCallJsonSerializerOptions;
            set => _toolCallJsonSerializerOptions = Throw.IfNull(value);
        }

        public virtual void Dispose()
        {
            if (_httpClient != VllmUtilities.SharedClient)
            {
                _httpClient.Dispose();
            }
        }

        public virtual async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            _ = Throw.IfNull(messages);
            if (_apiMode == VllmApiMode.Responses)
            {
                return await GetResponsesApiResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            }
            else if (_apiMode == VllmApiMode.AnthropicMessages)
            {
                return await GetAnthropicMessagesResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            }

            string apiEndpoint = GetChatEndpoint();
            const int maxAttempts = 2; // retry at most once for malformed tool-call protocol payloads

            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                using var httpResponse = await _httpClient.PostAsJsonAsync(
                    apiEndpoint,
                    ToVllmChatRequest(messages, options, stream: false),
                    JsonContext.Default.VllmOpenAIChatRequest,
                    cancellationToken).ConfigureAwait(false);

                if (!httpResponse.IsSuccessStatusCode)
                {
                    await VllmUtilities.ThrowUnsuccessfulVllmResponseAsync(httpResponse, cancellationToken).ConfigureAwait(false);
                }

                var response = (await httpResponse.Content.ReadFromJsonAsync(
                    JsonContext.Default.VllmChatResponse,
                    cancellationToken).ConfigureAwait(false))!;

                if (response.Choices is null || response.Choices.Length == 0)
                {
                    throw new InvalidOperationException("未返回任何响应选项。");
                }

                var choice = response.Choices[0];
                var responseMessage = choice.Message;
                string reason = responseMessage?.ReasoningContent?.ToString() ?? string.Empty;

                if (string.IsNullOrEmpty(reason))
                {
                    reason = responseMessage?.Reasoning ?? string.Empty;
                }

                if (string.IsNullOrEmpty(reason) && responseMessage?.ReasoningDetails?.FirstOrDefault(x => x.Type == "reasoning.text") is { } detail)
                {
                    reason = detail.Text;
                }

                try
                {
                    var retMessage = FromVllmMessage(responseMessage!, options, choice.FinishReason);
                    bool hasToolCall = retMessage.Contents.Any(c => c is FunctionCallContent);

                    return new ReasoningChatResponse(retMessage, reason)
                    {
                        CreatedAt = DateTimeOffset.FromUnixTimeSeconds(response.Created).UtcDateTime,
                        FinishReason = hasToolCall ? ChatFinishReason.ToolCalls : ToFinishReason(response.Choices?.FirstOrDefault()?.FinishReason),
                        ModelId = response.Model ?? options?.ModelId ?? _metadata.DefaultModelId,
                        ResponseId = response.Id,
                        Usage = ParseVllmChatResponseUsage(response),
                    };
                }
                catch (InvalidOperationException ex) when (
                    attempt < maxAttempts &&
                    string.Equals(choice.FinishReason, "tool_calls", StringComparison.OrdinalIgnoreCase) &&
                    IsMalformedToolCallProtocolException(ex))
                {
                    // Retry once for provider protocol inconsistency:
                    // finish_reason == tool_calls but tool_calls payload is malformed (e.g., empty function.name)
                    int backoffMs = 100 + Random.Shared.Next(0, 201);
                    Trace.TraceWarning(
                        "[{0}] Malformed tool-call protocol payload in non-stream GetResponseAsync. Retry attempt {1}/{2} after {3}ms (finish_reason=tool_calls, responseId={4}, model={5}). Error={6}",
                        ProviderName,
                        attempt + 1,
                        maxAttempts,
                        backoffMs,
                        response.Id ?? "(null)",
                        response.Model ?? options?.ModelId ?? _metadata.DefaultModelId ?? "(null)",
                        ex.Message);

                    await Task.Delay(backoffMs, cancellationToken).ConfigureAwait(false);
                    continue;
                }
            }

            throw new InvalidOperationException("Unreachable: GetResponseAsync retry loop exhausted unexpectedly.");
        }

        public virtual object? GetService(Type serviceType, object? serviceKey = null)
        {
            return
                serviceKey is not null ? null :
                serviceType == typeof(ChatClientMetadata) ? _metadata :
                serviceType.IsInstanceOfType(this) ? this :
                null;
        }

        public virtual async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            _ = Throw.IfNull(messages);
            if (_apiMode == VllmApiMode.Responses)
            {
                await foreach (var update in GetResponsesApiStreamingResponseAsync(messages, options, cancellationToken).ConfigureAwait(false))
                {
                    yield return update;
                }

                yield break;
            }
            else if (_apiMode == VllmApiMode.AnthropicMessages)
            {
                await foreach (var update in GetAnthropicMessagesStreamingResponseAsync(messages, options, cancellationToken).ConfigureAwait(false))
                {
                    yield return update;
                }

                yield break;
            }

            string apiEndpoint = GetChatEndpoint();
            using HttpRequestMessage request = new(HttpMethod.Post, apiEndpoint)
            {
                Content = JsonContent.Create(ToVllmChatRequest(messages, options, stream: true), JsonContext.Default.VllmOpenAIChatRequest)
            };
            using var httpResponse = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

            if (!httpResponse.IsSuccessStatusCode)
            {
                await VllmUtilities.ThrowUnsuccessfulVllmResponseAsync(httpResponse, cancellationToken).ConfigureAwait(false);
            }

            var responseId = Guid.NewGuid().ToString("N");

            using var httpResponseStream = await httpResponse.Content
#if NET
                .ReadAsStreamAsync(cancellationToken)
#else
                .ReadAsStreamAsync()
#endif
                .ConfigureAwait(false);

            using var streamReader = new StreamReader(httpResponseStream);
            bool enableLegacyToolCallTextFallback = EnableLegacyToolCallTextFallback(options);
            bool allowStructuredToolCallTextParsing = AllowsTextToolCallParsing(options);
            string bufferMsg = string.Empty;
            var reasoningContentBuffer = new System.Text.StringBuilder();
            // 按 tool_calls[].index 缓冲多个并行工具调用
            var toolCallBuffers = new Dictionary<int, (string? Id, string Name, string Arguments)>();
            bool thinking = true;
            bool emittedToolCallUpdate = false;
            bool withheldStructuredText = false;
            string? finalFinishReason = null;
            string bufferToolCall = string.Empty;
            var chatUsage = new VllmCompletionUsageAccumulator("prompt_tokens_details.cached_tokens");
            string? usageModelId = options?.ModelId ?? _metadata.DefaultModelId;
            bool sawDone = false;
            yield return new ChatResponseUpdate
            {
                CreatedAt = DateTimeOffset.Now,
                FinishReason = null,
                ModelId = options?.ModelId ?? _metadata.DefaultModelId,
                ResponseId = responseId,
                Role = new ChatRole("assistant"),
                Contents = new List<AIContent>(),
            };

#if NET
            while ((await streamReader.ReadLineAsync(cancellationToken).ConfigureAwait(false)) is { } line)
#else
            while ((await streamReader.ReadLineAsync().ConfigureAwait(false)) is { } line)
#endif
            {
                if (IsSseNonDataLine(line))
                {
                    continue;
                }

                string jsonPart = Regex.Replace(line, @"^data:\s*", "");

                if (string.IsNullOrEmpty(jsonPart))
                {
                    continue;
                }
                else if (jsonPart == "[DONE]")
                {
                    sawDone = true;
                    break;
                }

                var chunk = JsonSerializer.Deserialize(jsonPart, JsonContext.Default.VllmChatStreamResponse);

                // 每帧 usage 都是同一次响应的累计快照：按字段合并最新值，流正常结束后只发一个聚合用量更新。
                if (chunk?.Usage is { } streamUsage)
                {
                    chatUsage.Merge(streamUsage);
                    usageModelId = chunk.Model ?? usageModelId;
                }

                if (chunk == null || chunk.Choices == null || chunk.Choices.Count == 0)
                {
                    continue;
                }

                var choice = chunk.Choices[0];
                if (finalFinishReason is not null && HasStreamingContent(choice.Delta))
                {
                    throw new InvalidOperationException("Chat Completions emitted content after its finish reason.");
                }
                if (!string.IsNullOrEmpty(choice.FinishReason))
                {
                    if (finalFinishReason is not null && finalFinishReason != choice.FinishReason)
                    {
                        throw new InvalidOperationException("Chat Completions emitted conflicting finish reasons.");
                    }
                    finalFinishReason = choice.FinishReason;
                }

                // 按 index 缓冲每个工具调用的 id/name/arguments 片段
                if (choice.Delta?.ToolCalls is { Length: > 0 } deltaToolCalls)
                {
                    foreach (var tc in deltaToolCalls)
                    {
                        int idx = tc.Index ?? 0;
                        if (!toolCallBuffers.TryGetValue(idx, out var buf))
                        {
                            buf = (null, string.Empty, string.Empty);
                        }

                        if (!string.IsNullOrEmpty(tc.Id))
                        {
                            buf.Id = tc.Id;
                        }

                        if (!string.IsNullOrEmpty(tc.Function?.Name))
                        {
                            buf.Name = tc.Function.Name;
                        }

                        buf.Arguments += tc.Function?.Arguments?.ToString() ?? string.Empty;
                        toolCallBuffers[idx] = buf;
                    }
                }

                // 当 finish_reason 为 tool_calls 时，flush 所有缓冲的工具调用
                if (choice.FinishReason == "tool_calls" && toolCallBuffers.Count > 0)
                {
                    foreach (var kvp in toolCallBuffers.OrderBy(k => k.Key))
                    {
                        if (!string.IsNullOrEmpty(kvp.Value.Name))
                        {
                            emittedToolCallUpdate = true;
                            yield return BuildToolCallUpdate(responseId, new VllmFunctionToolCall
                            {
                                Name = kvp.Value.Name,
                                Arguments = kvp.Value.Arguments
                            }, kvp.Value.Id);
                        }
                    }

                    toolCallBuffers.Clear();
                }

                if (choice.Delta is { } message)
                {
                    var reasoningUpdate = HandleStreamingReasoningContent(message, responseId, chunk.Model ?? Metadata.DefaultModelId ?? string.Empty);
                    if (reasoningUpdate != null)
                    {
                        if (!string.IsNullOrEmpty(message.ReasoningContent))
                        {
                            reasoningContentBuffer.Append(message.ReasoningContent);
                        }
                        else if (!string.IsNullOrEmpty(message.Reasoning))
                        {
                            reasoningContentBuffer.Append(message.Reasoning);
                        }
                        else if (message.ReasoningDetails?.FirstOrDefault(x => x.Type == "reasoning.text") is { } detail && !string.IsNullOrEmpty(detail.Text))
                        {
                            reasoningContentBuffer.Append(detail.Text);
                        }

                        // reasoning 可能与 tool_calls/content 同帧共存，不能直接 continue
                        yield return reasoningUpdate;
                    }

                    bufferMsg += message.Content ?? string.Empty;
                    var bufferCopy = bufferMsg;
                    var funcList = new List<(VllmFunctionToolCall Call, string? CallId)>();

                    // 逐 chunk 检测已完成的工具调用（单工具场景兼容）
                    foreach (var call in message.ToolCalls ?? [])
                    {
                        int idx = call.Index ?? 0;
                        if (toolCallBuffers.TryGetValue(idx, out var buf))
                        {
                            bool isJsonComplete = false;
                            try
                            {
                                if (!string.IsNullOrEmpty(buf.Name) && !string.IsNullOrEmpty(buf.Arguments))
                                {
                                    isJsonComplete = VllmUtilities.IsValidJson(buf.Arguments) &&
                                                     ToolcallParser.GetBraceDepth(buf.Arguments) == 0;
                                }
                            }
                            catch (Exception)
                            {
                            }

                            if (isJsonComplete)
                            {
                                funcList.Add((new VllmFunctionToolCall
                                {
                                    Name = buf.Name,
                                    Arguments = buf.Arguments
                                }, buf.Id));
                                toolCallBuffers.Remove(idx);
                            }
                        }
                    }

                    if (enableLegacyToolCallTextFallback)
                    {
                        if (ToolcallParser.TryFlushClosedToolCallBlocks(ref bufferCopy, out var tcalls))
                        {
                            funcList.AddRange(tcalls.Select(call => (call, (string?)null)));
                            bufferMsg = bufferCopy;
                        }
                    }

                    if (funcList.Count > 0)
                    {
                        foreach (var call in funcList)
                        {
                            emittedToolCallUpdate = true;
                            yield return BuildToolCallUpdate(responseId, call.Call, call.CallId, reasoningContentBuffer.Length > 0 ? reasoningContentBuffer.ToString() : null);
                        }

                        bufferCopy = string.Empty;
                        continue;
                    }

                    bool inToolCallBlock = enableLegacyToolCallTextFallback && ToolcallParser.IsInsideIncompleteToolCall(bufferCopy);
                    bool isUnclosed = enableLegacyToolCallTextFallback && ToolcallParser.HasUnclosedToolCall(bufferMsg);

                    if (!inToolCallBlock && !isUnclosed &&
                        !string.IsNullOrEmpty(message.Content))
                    {
                        if (allowStructuredToolCallTextParsing &&
                            CouldContainBareToolCall(bufferMsg) &&
                            !emittedToolCallUpdate)
                        {
                            withheldStructuredText = true;
                            continue;
                        }

                        if (enableLegacyToolCallTextFallback && (message.Content is "<" or "<tool"))
                        {
                            bufferToolCall += message.Content;
                        }
                        if (enableLegacyToolCallTextFallback && bufferToolCall.Length > 0 && bufferToolCall.Length < 11)
                        {
                            bufferToolCall += message.Content;
                            continue;
                        }
                        // A split "[" may have held back both the bracket and preceding prose.
                        if (withheldStructuredText)
                        {
                            message.Content = bufferMsg;
                            withheldStructuredText = false;
                        }
                        message.Content = message.Content.Replace("</think>", "");
                        thinking = false;
                        yield return BuildTextUpdate(responseId, message.Content, thinking);
                        bufferMsg = string.Empty;
                    }
                }
            }

            // 流结束后，flush 所有仍在缓冲中的工具调用（防止 finish_reason 缺失或非标准值）
            if (toolCallBuffers.Count > 0)
            {
                foreach (var kvp in toolCallBuffers.OrderBy(k => k.Key))
                {
                    if (!string.IsNullOrEmpty(kvp.Value.Name))
                    {
                            emittedToolCallUpdate = true;
                            yield return BuildToolCallUpdate(responseId, new VllmFunctionToolCall
                        {
                            Name = kvp.Value.Name,
                            Arguments = kvp.Value.Arguments
                            }, kvp.Value.Id, reasoningContentBuffer.Length > 0 ? reasoningContentBuffer.ToString() : null);
                    }
                }

                toolCallBuffers.Clear();
            }

            // Some providers set finish_reason=tool_calls but put the call in assistant text,
            // e.g. [{"name":"Search","arguments":{"question":"..."}}].
            if (allowStructuredToolCallTextParsing &&
                !emittedToolCallUpdate &&
                withheldStructuredText &&
                !string.IsNullOrEmpty(bufferMsg) &&
                ToolcallParser.ContainsJsonContainerStart(bufferMsg))
            {
                var candidate = bufferMsg;
                if (ToolcallParser.TryExtractBareToolCallsJson(ref candidate, out var remainingBareJsonCalls) &&
                    (IsToolCallFinishReason(finalFinishReason) || AreKnownToolCalls(remainingBareJsonCalls, options)))
                {
                    bufferMsg = candidate;
                    foreach (var call in remainingBareJsonCalls)
                    {
                        emittedToolCallUpdate = true;
                        yield return BuildToolCallUpdate(responseId, call, null);
                    }
                }
            }

            // 流结束后，flush bufferMsg 中可能残留的 <tool_call> 块
            if (enableLegacyToolCallTextFallback && !string.IsNullOrEmpty(bufferMsg))
            {
                ToolcallParser.TryFlushClosedToolCallBlocks(ref bufferMsg, out var remainingCalls);
                foreach (var call in remainingCalls)
                {
                    emittedToolCallUpdate = true;
                    yield return BuildToolCallUpdate(responseId, call, null);
                }
            }

            if (!emittedToolCallUpdate && withheldStructuredText && !string.IsNullOrEmpty(bufferMsg))
            {
                yield return BuildTextUpdate(responseId, bufferMsg, false);
            }

            // 只有收到 [DONE] 的正常结束才发用量；缺少终止标志的 EOF 仍按原逻辑发出已知的 finish，但不冒充完整用量。
            if (sawDone && chatUsage.ToUsageDetails() is { } chatFinalUsage)
            {
                yield return BuildFinalUsageUpdate(responseId, usageModelId, chatFinalUsage);
            }

            var finishReason = ResolveStreamingFinishReason(ToFinishReason(finalFinishReason), emittedToolCallUpdate);
            if (finishReason.HasValue)
            {
                yield return BuildCompletionUpdate(responseId, options?.ModelId ?? _metadata.DefaultModelId, finishReason.Value);
            }
        }

        private async Task<ChatResponse> GetResponsesApiResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options, CancellationToken cancellationToken)
        {
            using var httpResponse = await _httpClient.PostAsJsonAsync(
                GetResponsesEndpoint(),
                ToVllmResponsesRequest(messages, options, stream: false),
                JsonContext.Default.VllmResponsesRequest,
                cancellationToken).ConfigureAwait(false);

            if (!httpResponse.IsSuccessStatusCode)
            {
                await VllmUtilities.ThrowUnsuccessfulVllmResponseAsync(httpResponse, cancellationToken).ConfigureAwait(false);
            }

            var response = (await httpResponse.Content.ReadFromJsonAsync(
                JsonContext.Default.VllmResponsesResponse,
                cancellationToken).ConfigureAwait(false))!;

            var (message, reasoning) = FromVllmResponsesResponse(response);
            bool hasToolCall = message.Contents.Any(c => c is FunctionCallContent);

            return new ReasoningChatResponse(message, reasoning)
            {
                CreatedAt = response.CreatedAt > 0
                    ? DateTimeOffset.FromUnixTimeSeconds(response.CreatedAt).UtcDateTime
                    : DateTimeOffset.UtcNow,
                FinishReason = hasToolCall ? ChatFinishReason.ToolCalls : ToResponsesFinishReason(response.Status),
                ModelId = response.Model ?? options?.ModelId ?? _metadata.DefaultModelId,
                ResponseId = response.Id,
                Usage = ParseVllmResponsesUsage(response.Usage),
            };
        }

        private async IAsyncEnumerable<ChatResponseUpdate> GetResponsesApiStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            using HttpRequestMessage request = new(HttpMethod.Post, GetResponsesEndpoint())
            {
                Content = JsonContent.Create(ToVllmResponsesRequest(messages, options, stream: true), JsonContext.Default.VllmResponsesRequest)
            };

            using var httpResponse = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!httpResponse.IsSuccessStatusCode)
            {
                await VllmUtilities.ThrowUnsuccessfulVllmResponseAsync(httpResponse, cancellationToken).ConfigureAwait(false);
            }

            string responseId = Guid.NewGuid().ToString("N");
            string modelId = options?.ModelId ?? _metadata.DefaultModelId ?? string.Empty;
            bool emittedText = false;
            bool emittedToolCallUpdate = false;
            string? finalStatus = null;
            var responsesUsage = new VllmCompletionUsageAccumulator("input_tokens_details.cached_tokens");
            bool sawCompleted = false;
            var reasoningContentBuffer = new System.Text.StringBuilder();
            var toolCallBuffers = new Dictionary<string, (string? Name, string? CallId, string Arguments)>(StringComparer.Ordinal);

            yield return new ChatResponseUpdate
            {
                CreatedAt = DateTimeOffset.Now,
                FinishReason = null,
                ModelId = modelId,
                ResponseId = responseId,
                Role = ChatRole.Assistant,
                Contents = new List<AIContent>(),
            };

            using var httpResponseStream = await httpResponse.Content
#if NET
                .ReadAsStreamAsync(cancellationToken)
#else
                .ReadAsStreamAsync()
#endif
                .ConfigureAwait(false);

            using var streamReader = new StreamReader(httpResponseStream);
#if NET
            while ((await streamReader.ReadLineAsync(cancellationToken).ConfigureAwait(false)) is { } line)
#else
            while ((await streamReader.ReadLineAsync().ConfigureAwait(false)) is { } line)
#endif
            {
                if (IsSseNonDataLine(line))
                {
                    continue;
                }

                string jsonPart = Regex.Replace(line, @"^data:\s*", "");
                if (string.IsNullOrEmpty(jsonPart))
                {
                    continue;
                }
                else if (jsonPart == "[DONE]")
                {
                    break;
                }

                var chunk = JsonSerializer.Deserialize(jsonPart, JsonContext.Default.VllmChatStreamResponse);
                if (chunk is null)
                {
                    continue;
                }

                if (chunk.Response?.Id is { Length: > 0 } streamedResponseId)
                {
                    responseId = streamedResponseId;
                }

                if (chunk.Response?.Model is { Length: > 0 } streamedModelId)
                {
                    modelId = streamedModelId;
                }

                if (finalStatus is not null && chunk.Type is
                    ("response.output_text.delta" or "response.reasoning_summary_text.delta" or
                     "response.reasoning_text.delta" or
                     "response.output_item.added" or "response.output_item.done" or
                     "response.function_call_arguments.delta" or "response.function_call_arguments.done"))
                {
                    throw new InvalidOperationException("Responses emitted content after completion.");
                }
                switch (chunk.Type)
                {
                    case "response.output_text.delta":
                        if (!string.IsNullOrEmpty(chunk.Delta))
                        {
                            emittedText = true;
                            yield return BuildResponsesTextUpdate(responseId, modelId, chunk.Delta, thinking: false);
                        }
                        break;

                    case "response.reasoning_summary_text.delta":
                    case "response.reasoning_text.delta":
                        if (!string.IsNullOrEmpty(chunk.Delta))
                        {
                            reasoningContentBuffer.Append(chunk.Delta);
                            yield return BuildResponsesTextUpdate(responseId, modelId, chunk.Delta, thinking: true);
                        }
                        break;

                    case "response.output_item.added":
                        if (chunk.Item?.Type == "function_call")
                        {
                            string key = GetResponsesToolCallKey(chunk.ItemId ?? chunk.Item.Id, chunk.OutputIndex);
                            toolCallBuffers[key] = (chunk.Item.Name, chunk.Item.CallId, chunk.Item.Arguments ?? string.Empty);
                        }
                        break;

                    case "response.function_call_arguments.delta":
                        {
                            string key = GetResponsesToolCallKey(chunk.ItemId, chunk.OutputIndex);
                            toolCallBuffers.TryGetValue(key, out var buffer);
                            buffer.Arguments += chunk.Delta ?? string.Empty;
                            toolCallBuffers[key] = buffer;
                            break;
                        }

                    case "response.function_call_arguments.done":
                        {
                            string key = GetResponsesToolCallKey(chunk.ItemId, chunk.OutputIndex);
                            toolCallBuffers.TryGetValue(key, out var buffer);
                            toolCallBuffers[key] = (
                                chunk.Name ?? buffer.Name,
                                chunk.CallId ?? buffer.CallId,
                                chunk.Arguments ?? buffer.Arguments);
                            break;
                        }

                    case "response.output_item.done":
                        if (chunk.Item?.Type == "function_call")
                        {
                            string key = GetResponsesToolCallKey(chunk.ItemId ?? chunk.Item.Id, chunk.OutputIndex);
                            toolCallBuffers.TryGetValue(key, out var buffer);
                            var name = chunk.Item.Name ?? buffer.Name;
                            if (!string.IsNullOrWhiteSpace(name))
                            {
                                emittedToolCallUpdate = true;
                                yield return BuildToolCallUpdate(responseId, new VllmFunctionToolCall
                                {
                                    Name = name,
                                    Arguments = chunk.Item.Arguments ?? buffer.Arguments
                                }, chunk.Item.CallId ?? buffer.CallId, reasoningContentBuffer.Length > 0 ? reasoningContentBuffer.ToString() : null);
                            }
                            toolCallBuffers.Remove(key);
                        }
                        break;

                    case "response.completed":
                    case "response.incomplete":
                        if (chunk.Response is { } terminal)
                        {
                            var terminalStatus = terminal.Status ?? (chunk.Type == "response.incomplete" ? "incomplete" : "completed");
                            if (finalStatus is not null && terminalStatus is not null && finalStatus != terminalStatus)
                            {
                                throw new InvalidOperationException("Responses emitted conflicting completion statuses.");
                            }
                            finalStatus = terminalStatus;
                            if (!emittedText && !string.IsNullOrEmpty(terminal.OutputText))
                            {
                                yield return BuildResponsesTextUpdate(responseId, modelId, terminal.OutputText, thinking: false);
                            }

                            // response.completed / response.incomplete 既是正常/截断终止标志，也带累计用量；先合并，循环结束后（finish 之前）只发一个用量更新。
                            responsesUsage.Merge(terminal.Usage);
                            sawCompleted = true;
                        }
                        break;

                    case "response.failed":
                        throw new InvalidOperationException(
                            chunk.Response?.Error?.Message ??
                            chunk.Error?.Message ??
                            chunk.Message ??
                            chunk.Text ??
                            "Responses API streaming returned a failed response.");

                    case "error":
                        throw new InvalidOperationException(
                            chunk.Error?.Message ??
                            chunk.Message ??
                            chunk.Text ??
                            chunk.Delta ??
                            "Responses API streaming returned an error event.");
                }
            }

            foreach (var buffered in toolCallBuffers.Values)
            {
                if (!string.IsNullOrWhiteSpace(buffered.Name))
                {
                    emittedToolCallUpdate = true;
                    yield return BuildToolCallUpdate(responseId, new VllmFunctionToolCall
                    {
                        Name = buffered.Name,
                        Arguments = buffered.Arguments
                    }, buffered.CallId, reasoningContentBuffer.Length > 0 ? reasoningContentBuffer.ToString() : null);
                }
            }
            if (sawCompleted && responsesUsage.ToUsageDetails() is { } responsesFinalUsage)
            {
                yield return BuildFinalUsageUpdate(responseId, modelId, responsesFinalUsage);
            }

            var finishReason = ResolveStreamingFinishReason(ToResponsesFinishReason(finalStatus), emittedToolCallUpdate);
            if (finishReason.HasValue)
            {
                yield return BuildCompletionUpdate(responseId, modelId, finishReason.Value);
            }
        }

        private async Task<ChatResponse> GetAnthropicMessagesResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options, CancellationToken cancellationToken)
        {
            using var httpResponse = await _httpClient.PostAsJsonAsync(
                GetAnthropicMessagesEndpoint(),
                ToVllmAnthropicMessagesRequest(messages, options, stream: false),
                JsonContext.Default.VllmAnthropicMessagesRequest,
                cancellationToken).ConfigureAwait(false);

            if (!httpResponse.IsSuccessStatusCode)
            {
                await VllmUtilities.ThrowUnsuccessfulVllmResponseAsync(httpResponse, cancellationToken).ConfigureAwait(false);
            }

            if (VllmClaudeSonnet55.IsFamily(options?.ModelId ?? _metadata.DefaultModelId))
            {
#if NET
                var sonnetBody = await httpResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
#else
                var sonnetBody = await httpResponse.Content.ReadAsStringAsync().ConfigureAwait(false);
#endif
                return FromSonnet55AnthropicMessagesResponse(sonnetBody, options);
            }

            var response = (await httpResponse.Content.ReadFromJsonAsync(
                JsonContext.Default.VllmAnthropicMessagesResponse,
                cancellationToken).ConfigureAwait(false))!;

            var (message, reasoning) = FromVllmAnthropicMessagesResponse(response);
            bool hasToolCall = message.Contents.Any(c => c is FunctionCallContent);

            return new ReasoningChatResponse(message, reasoning)
            {
                CreatedAt = DateTimeOffset.UtcNow,
                FinishReason = hasToolCall ? ChatFinishReason.ToolCalls : ToAnthropicFinishReason(response.StopReason),
                ModelId = response.Model ?? options?.ModelId ?? _metadata.DefaultModelId,
                ResponseId = response.Id,
                Usage = ParseVllmAnthropicUsage(response.Usage),
            };
        }

        /// <summary>
        /// Sonnet 5.5 non-streaming response. The wire JSON is read with <see cref="JsonDocument"/> so every thinking / redacted_thinking block keeps its
        /// exact original JSON (type, thinking, signature, data, unknown properties) in a versioned opaque <see cref="TextReasoningContent"/>:
        /// the display text (if any) is a separate display-only item, the opaque item has an empty Text, and no legacy reasoning_content / anthropic_thinking /
        /// anthropic_content_blocks copies are produced. An unknown block type is rejected, not dropped.
        /// </summary>
        private ChatResponse FromSonnet55AnthropicMessagesResponse(string body, ChatOptions? options)
        {
            var response = JsonSerializer.Deserialize(body, JsonContext.Default.VllmAnthropicMessagesResponse)
                ?? throw new InvalidOperationException("Anthropic Messages returned an empty response.");

            var contents = new List<AIContent>();
            var reasoning = new System.Text.StringBuilder();
            var usageAccumulator = new VllmAnthropicUsageAccumulator();

            using (var document = JsonDocument.Parse(body))
            {
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("usage", out var responseUsage))
                {
                    usageAccumulator.Merge(responseUsage);
                }

                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("content", out var blocks) &&
                    blocks.ValueKind == JsonValueKind.Array)
                {
                    foreach (var block in blocks.EnumerateArray())
                    {
                        var type = VllmClaudeSonnet55.GetString(block, "type");
                        switch (type)
                        {
                            case "text":
                                if (VllmClaudeSonnet55.GetString(block, "text") is { Length: > 0 } blockText)
                                {
                                    contents.Add(new TextContent(blockText));
                                }

                                break;
                            case "thinking":
                                if (VllmClaudeSonnet55.GetString(block, "thinking") is { Length: > 0 } thinkingText)
                                {
                                    contents.Add(new TextReasoningContent(thinkingText));
                                    reasoning.Append(thinkingText);
                                }

                                contents.Add(VllmClaudeSonnet55.CreateOpaqueItem(block));
                                break;
                            case "redacted_thinking":
                                contents.Add(VllmClaudeSonnet55.CreateOpaqueItem(block));
                                break;
                            case "tool_use":
                                contents.Add(ToFunctionCallContent(new VllmFunctionToolCall
                                {
                                    Name = VllmClaudeSonnet55.GetString(block, "name") ?? string.Empty,
                                    Arguments = block.TryGetProperty("input", out var input) && input.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                                        ? input.GetRawText()
                                        : "{}"
                                }, VllmClaudeSonnet55.GetString(block, "id")));
                                break;
                            default:
                                throw new NotSupportedException(
                                    $"Anthropic Messages returned a content block of type '{type ?? "(missing)"}', which this SDK does not support for Claude Sonnet 5.5; the response was rejected instead of dropping the block.");
                        }
                    }
                }
            }

            var message = new ChatMessage(ChatRole.Assistant, contents) { RawRepresentation = response };
            bool hasToolCall = contents.Any(c => c is FunctionCallContent);

            return new ReasoningChatResponse(message, reasoning.ToString())
            {
                CreatedAt = DateTimeOffset.UtcNow,
                FinishReason = hasToolCall ? ChatFinishReason.ToolCalls : ToAnthropicFinishReason(response.StopReason),
                ModelId = response.Model ?? options?.ModelId ?? _metadata.DefaultModelId,
                ResponseId = response.Id,
                Usage = usageAccumulator.ToUsageDetails(),
            };
        }

        private async IAsyncEnumerable<ChatResponseUpdate> GetSonnet55StreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            using HttpRequestMessage request = new(HttpMethod.Post, GetAnthropicMessagesEndpoint())
            {
                Content = JsonContent.Create(ToVllmAnthropicMessagesRequest(messages, options, stream: true), JsonContext.Default.VllmAnthropicMessagesRequest)
            };

            using var httpResponse = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!httpResponse.IsSuccessStatusCode)
            {
                await VllmUtilities.ThrowUnsuccessfulVllmResponseAsync(httpResponse, cancellationToken).ConfigureAwait(false);
            }

            string responseId = Guid.NewGuid().ToString("N");
            string modelId = options?.ModelId ?? _metadata.DefaultModelId ?? string.Empty;
            var blocks = new Dictionary<int, VllmClaudeSonnet55.StreamBlock>();
            var usage = new VllmAnthropicUsageAccumulator();
            bool sawMessageStop = false;
            bool emittedToolCallUpdate = false;
            string? finalStopReason = null;

            yield return new ChatResponseUpdate
            {
                CreatedAt = DateTimeOffset.Now,
                FinishReason = null,
                ModelId = modelId,
                ResponseId = responseId,
                Role = ChatRole.Assistant,
                Contents = new List<AIContent>(),
            };

            using var httpResponseStream = await httpResponse.Content
#if NET
                .ReadAsStreamAsync(cancellationToken)
#else
                .ReadAsStreamAsync()
#endif
                .ConfigureAwait(false);

            using var streamReader = new StreamReader(httpResponseStream);
#if NET
            while ((await streamReader.ReadLineAsync(cancellationToken).ConfigureAwait(false)) is { } line)
#else
            while ((await streamReader.ReadLineAsync().ConfigureAwait(false)) is { } line)
#endif
            {
                if (IsSseNonDataLine(line))
                {
                    continue;
                }

                string jsonPart = Regex.Replace(line, @"^data:\s*", "");
                if (string.IsNullOrEmpty(jsonPart) || jsonPart == "[DONE]")
                {
                    continue;
                }

                JsonDocument document;
                try
                {
                    document = JsonDocument.Parse(jsonPart);
                }
                catch (JsonException ex)
                {
                    throw new InvalidOperationException("Anthropic Messages emitted a malformed stream event.", ex);
                }

                using (document)
                {
                    var root = document.RootElement;
                    var eventType = VllmClaudeSonnet55.GetString(root, "type");

                    if (eventType == "message_start" && root.TryGetProperty("message", out var startMessage))
                    {
                        if (VllmClaudeSonnet55.GetString(startMessage, "id") is { Length: > 0 } messageId)
                        {
                            responseId = messageId;
                        }

                        if (VllmClaudeSonnet55.GetString(startMessage, "model") is { Length: > 0 } messageModel)
                        {
                            modelId = messageModel;
                        }

                        if (startMessage.TryGetProperty("usage", out var startUsage))
                        {
                            usage.Merge(startUsage);
                        }
                    }

                    if (finalStopReason is not null && eventType is "content_block_start" or "content_block_delta" or "content_block_stop")
                    {
                        throw new InvalidOperationException("Anthropic Messages emitted content after its stop reason.");
                    }

                    var index = VllmClaudeSonnet55.GetInt(root, "index") ?? 0;
                    switch (eventType)
                    {
                        case "error":
                            throw new InvalidOperationException("Anthropic Messages reported an error event in the stream.");

                        case "message_stop":
                            sawMessageStop = true;
                            break;

                        case "content_block_start":
                            {
                                if (!root.TryGetProperty("content_block", out var start) || start.ValueKind != JsonValueKind.Object)
                                {
                                    throw new InvalidOperationException("Anthropic Messages emitted content_block_start without a content block.");
                                }

                                if (blocks.ContainsKey(index))
                                {
                                    throw new InvalidOperationException("Anthropic Messages started a content block index that is still open.");
                                }

                                var blockType = VllmClaudeSonnet55.GetString(start, "type");
                                switch (blockType)
                                {
                                    case "text":
                                        blocks[index] = new VllmClaudeSonnet55.StreamBlock("text", start.Clone());
                                        if (VllmClaudeSonnet55.GetString(start, "text") is { Length: > 0 } initialText)
                                        {
                                            yield return BuildResponsesTextUpdate(responseId, modelId, initialText, thinking: false);
                                        }

                                        break;
                                    case "thinking":
                                        {
                                            var state = new VllmClaudeSonnet55.StreamBlock("thinking", start.Clone());
                                            blocks[index] = state;
                                            if (VllmClaudeSonnet55.GetString(start, "signature") is { Length: > 0 } initialSignature)
                                            {
                                                state.Signature.Append(initialSignature);
                                            }

                                            if (VllmClaudeSonnet55.GetString(start, "thinking") is { Length: > 0 } initialThinking)
                                            {
                                                state.Thinking.Append(initialThinking);
                                                yield return BuildAnthropicReasoningUpdate(responseId, modelId, new TextReasoningContent(initialThinking));
                                            }

                                            break;
                                        }

                                    case "redacted_thinking":
                                        blocks[index] = new VllmClaudeSonnet55.StreamBlock("redacted_thinking", start.Clone());
                                        break;
                                    case "tool_use":
                                        {
                                            JsonElement? initialInput = start.TryGetProperty("input", out var inputElement) ? inputElement : null;
                                            blocks[index] = new VllmClaudeSonnet55.StreamBlock("tool_use", start.Clone())
                                            {
                                                ToolId = VllmClaudeSonnet55.GetString(start, "id"),
                                                ToolName = VllmClaudeSonnet55.GetString(start, "name"),
                                                ToolArguments = GetAnthropicToolInputBuffer(initialInput),
                                            };
                                            break;
                                        }

                                    default:
                                        throw new NotSupportedException(
                                            $"Anthropic Messages streamed a content block of type '{blockType ?? "(missing)"}', which this SDK does not support for Claude Sonnet 5.5; the stream was rejected instead of dropping the block.");
                                }

                                break;
                            }

                        case "content_block_delta":
                            {
                                if (!blocks.TryGetValue(index, out var state))
                                {
                                    throw new InvalidOperationException("Anthropic Messages emitted a content block delta for a block that was not started.");
                                }

                                if (!root.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                                {
                                    throw new InvalidOperationException("Anthropic Messages emitted content_block_delta without a delta.");
                                }

                                var deltaType = VllmClaudeSonnet55.GetString(delta, "type");
                                switch (deltaType)
                                {
                                    case "text_delta" when state.Type == "text":
                                        if (VllmClaudeSonnet55.GetString(delta, "text") is { Length: > 0 } textDelta)
                                        {
                                            yield return BuildResponsesTextUpdate(responseId, modelId, textDelta, thinking: false);
                                        }

                                        break;
                                    case "thinking_delta" when state.Type == "thinking":
                                        if (VllmClaudeSonnet55.GetString(delta, "thinking") is { Length: > 0 } thinkingDelta)
                                        {
                                            state.Thinking.Append(thinkingDelta);
                                            yield return BuildAnthropicReasoningUpdate(responseId, modelId, new TextReasoningContent(thinkingDelta));
                                        }

                                        break;
                                    case "signature_delta" when state.Type == "thinking":
                                        if (VllmClaudeSonnet55.GetString(delta, "signature") is { Length: > 0 } signatureDelta)
                                        {
                                            state.Signature.Append(signatureDelta);
                                        }

                                        break;
                                    case "input_json_delta" when state.Type == "tool_use":
                                        state.ToolArguments += VllmClaudeSonnet55.GetString(delta, "partial_json") ?? string.Empty;
                                        break;
                                    default:
                                        throw new NotSupportedException(
                                            $"Anthropic Messages streamed a '{deltaType ?? "(missing)"}' delta for a '{state.Type}' block, which this SDK does not support for Claude Sonnet 5.5.");
                                }

                                break;
                            }

                        case "content_block_stop":
                            {
                                if (!blocks.TryGetValue(index, out var state))
                                {
                                    throw new InvalidOperationException("Anthropic Messages stopped a content block that was not started.");
                                }

                                blocks.Remove(index);
                                switch (state.Type)
                                {
                                    case "thinking":
                                        yield return BuildAnthropicReasoningUpdate(
                                            responseId,
                                            modelId,
                                            VllmClaudeSonnet55.CreateOpaqueItem(VllmClaudeSonnet55.BuildThinkingBlock(state.Start, state.Thinking.ToString(), state.Signature.ToString())));
                                        break;
                                    case "redacted_thinking":
                                        yield return BuildAnthropicReasoningUpdate(responseId, modelId, VllmClaudeSonnet55.CreateOpaqueItem(state.Start));
                                        break;
                                    case "tool_use":
                                        if (!string.IsNullOrWhiteSpace(state.ToolName))
                                        {
                                            emittedToolCallUpdate = true;
                                            yield return BuildToolCallUpdate(responseId, new VllmFunctionToolCall
                                            {
                                                Name = state.ToolName!,
                                                Arguments = string.IsNullOrWhiteSpace(state.ToolArguments) ? "{}" : state.ToolArguments
                                            }, state.ToolId);
                                        }

                                        break;
                                }

                                break;
                            }

                        case "message_delta":
                            {
                                if (root.TryGetProperty("delta", out var messageDelta) &&
                                    VllmClaudeSonnet55.GetString(messageDelta, "stop_reason") is { } stopReason)
                                {
                                    if (finalStopReason is not null && finalStopReason != stopReason)
                                    {
                                        throw new InvalidOperationException("Anthropic Messages emitted conflicting stop reasons.");
                                    }

                                    finalStopReason = stopReason;
                                }

                                // 用量按字段取“最新累计值”合并（message_start 给输入/缓存，message_delta 给累计输出，可能重复输入），
                                // 流结束时只发一个合并后的 Usage 更新，避免下游把重复事件相加。
                                if (root.TryGetProperty("usage", out var usageElement))
                                {
                                    usage.Merge(usageElement);
                                }

                                break;
                            }
                    }
                }
            }

            if (blocks.Count > 0)
            {
                throw new InvalidOperationException("Anthropic Messages ended the stream with an unfinished content block.");
            }

            // 同一个 UsageDetails 既放进标准 Contents（UsageContent，ToChatResponse 与 QRE 适配器都认），也放在自定义 Usage 属性（兼容既有消费者）；只发这一次。
            // 只有收到 message_stop 的正常结束才发；缺少终止标志的 EOF 不冒充完整用量，finish 仍按原逻辑发出。
            if (sawMessageStop && usage.ToUsageDetails() is { } finalUsage)
            {
                yield return BuildFinalUsageUpdate(responseId, modelId, finalUsage);
            }

            var finishReason = ResolveStreamingFinishReason(ToAnthropicFinishReason(finalStopReason), emittedToolCallUpdate);
            if (finishReason.HasValue)
            {
                yield return BuildCompletionUpdate(responseId, modelId, finishReason.Value);
            }
        }

        private ChatResponseUpdate BuildAnthropicReasoningUpdate(string responseId, string modelId, AIContent content)
        {
            return new ReasoningChatResponseUpdate
            {
                CreatedAt = DateTimeOffset.Now,
                ModelId = string.IsNullOrWhiteSpace(modelId) ? _metadata.DefaultModelId : modelId,
                ResponseId = responseId,
                Role = ChatRole.Assistant,
                Thinking = true,
                Contents = new List<AIContent> { content }
            };
        }

        private async IAsyncEnumerable<ChatResponseUpdate> GetAnthropicMessagesStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (VllmClaudeSonnet55.IsFamily(options?.ModelId ?? _metadata.DefaultModelId))
            {
                await foreach (var sonnetUpdate in GetSonnet55StreamingResponseAsync(messages, options, cancellationToken).ConfigureAwait(false))
                {
                    yield return sonnetUpdate;
                }

                yield break;
            }

            using HttpRequestMessage request = new(HttpMethod.Post, GetAnthropicMessagesEndpoint())
            {
                Content = JsonContent.Create(ToVllmAnthropicMessagesRequest(messages, options, stream: true), JsonContext.Default.VllmAnthropicMessagesRequest)
            };

            using var httpResponse = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!httpResponse.IsSuccessStatusCode)
            {
                await VllmUtilities.ThrowUnsuccessfulVllmResponseAsync(httpResponse, cancellationToken).ConfigureAwait(false);
            }

            string responseId = Guid.NewGuid().ToString("N");
            string modelId = options?.ModelId ?? _metadata.DefaultModelId ?? string.Empty;
            var toolCallBuffers = new Dictionary<int, (string? Id, string? Name, string Arguments)>();
            var thinkingBuffer = new System.Text.StringBuilder();
            var genericUsage = new VllmAnthropicUsageAccumulator();
            bool sawMessageStop = false;
            bool emittedToolCallUpdate = false;
            string? finalStopReason = null;

            yield return new ChatResponseUpdate
            {
                CreatedAt = DateTimeOffset.Now,
                FinishReason = null,
                ModelId = modelId,
                ResponseId = responseId,
                Role = ChatRole.Assistant,
                Contents = new List<AIContent>(),
            };

            using var httpResponseStream = await httpResponse.Content
#if NET
                .ReadAsStreamAsync(cancellationToken)
#else
                .ReadAsStreamAsync()
#endif
                .ConfigureAwait(false);

            using var streamReader = new StreamReader(httpResponseStream);
#if NET
            while ((await streamReader.ReadLineAsync(cancellationToken).ConfigureAwait(false)) is { } line)
#else
            while ((await streamReader.ReadLineAsync().ConfigureAwait(false)) is { } line)
#endif
            {
                if (IsSseNonDataLine(line))
                {
                    continue;
                }

                string jsonPart = Regex.Replace(line, @"^data:\s*", "");
                if (string.IsNullOrEmpty(jsonPart) || jsonPart == "[DONE]")
                {
                    continue;
                }

                var chunk = JsonSerializer.Deserialize(jsonPart, JsonContext.Default.VllmAnthropicStreamEvent);
                if (chunk is null)
                {
                    continue;
                }

                if (chunk.Message?.Id is { Length: > 0 } messageId)
                {
                    responseId = messageId;
                }

                if (chunk.Message?.Model is { Length: > 0 } messageModel)
                {
                    modelId = messageModel;
                }

                if (chunk.Type == "message_start")
                {
                    genericUsage.Merge(chunk.Message?.Usage);
                }

                if (finalStopReason is not null && chunk.Type is
                    ("content_block_start" or "content_block_delta" or "content_block_stop"))
                {
                    throw new InvalidOperationException("Anthropic Messages emitted content after its stop reason.");
                }
                switch (chunk.Type)
                {
                    case "content_block_start":
                        if (chunk.ContentBlock?.Type == "tool_use")
                        {
                            toolCallBuffers[chunk.Index ?? 0] = (
                                chunk.ContentBlock.Id,
                                chunk.ContentBlock.Name,
                                GetAnthropicToolInputBuffer(chunk.ContentBlock.Input));
                        }
                        else if (chunk.ContentBlock?.Type == "text" && !string.IsNullOrEmpty(chunk.ContentBlock.Text))
                        {
                            yield return BuildResponsesTextUpdate(responseId, modelId, chunk.ContentBlock.Text, thinking: false);
                        }
                        else if (chunk.ContentBlock?.Type == "thinking" && !string.IsNullOrEmpty(chunk.ContentBlock.Thinking))
                        {
                            thinkingBuffer.Append(chunk.ContentBlock.Thinking);
                            yield return BuildResponsesTextUpdate(responseId, modelId, chunk.ContentBlock.Thinking, thinking: true);
                        }
                        break;

                    case "content_block_delta":
                        if (chunk.Delta?.Type == "text_delta" && !string.IsNullOrEmpty(chunk.Delta.Text))
                        {
                            yield return BuildResponsesTextUpdate(responseId, modelId, chunk.Delta.Text, thinking: false);
                        }
                        else if (chunk.Delta?.Type == "thinking_delta" && !string.IsNullOrEmpty(chunk.Delta.Thinking))
                        {
                            thinkingBuffer.Append(chunk.Delta.Thinking);
                            yield return BuildResponsesTextUpdate(responseId, modelId, chunk.Delta.Thinking, thinking: true);
                        }
                        else if (chunk.Delta?.Type == "input_json_delta")
                        {
                            int index = chunk.Index ?? 0;
                            toolCallBuffers.TryGetValue(index, out var buffer);
                            buffer.Arguments += chunk.Delta.PartialJson ?? string.Empty;
                            toolCallBuffers[index] = buffer;
                        }
                        break;

                    case "content_block_stop":
                        {
                            int index = chunk.Index ?? 0;
                            if (toolCallBuffers.TryGetValue(index, out var buffer) && !string.IsNullOrWhiteSpace(buffer.Name))
                            {
                                emittedToolCallUpdate = true;
                                yield return BuildToolCallUpdate(responseId, new VllmFunctionToolCall
                                {
                                    Name = buffer.Name,
                                    Arguments = string.IsNullOrWhiteSpace(buffer.Arguments) ? "{}" : buffer.Arguments
                                }, buffer.Id, thinkingBuffer.Length > 0 ? thinkingBuffer.ToString() : null);
                                toolCallBuffers.Remove(index);
                            }
                            break;
                        }

                    case "message_delta":
                        if (finalStopReason is not null && chunk.Delta?.StopReason is { } stopReason && finalStopReason != stopReason)
                        {
                            throw new InvalidOperationException("Anthropic Messages emitted conflicting stop reasons.");
                        }
                        finalStopReason = chunk.Delta?.StopReason ?? finalStopReason;
                        // 用量是同一次响应的累计快照（message_start 给输入/缓存，message_delta 给累计输出，可能重复输入）：按字段取最新值，不逐帧发出。
                        genericUsage.Merge(chunk.Usage);
                        break;

                    case "message_stop":
                        sawMessageStop = true;
                        break;
                }
            }

            // 只有收到 message_stop 的正常结束才发一个聚合用量；缺少终止标志的 EOF 不冒充完整用量，finish 仍按原逻辑发出。
            if (sawMessageStop && genericUsage.ToUsageDetails() is { } genericFinalUsage)
            {
                yield return BuildFinalUsageUpdate(responseId, modelId, genericFinalUsage);
            }

            var finishReason = ResolveStreamingFinishReason(ToAnthropicFinishReason(finalStopReason), emittedToolCallUpdate);
            if (finishReason.HasValue)
            {
                yield return BuildCompletionUpdate(responseId, modelId, finishReason.Value);
            }
        }

        protected virtual string GetChatEndpoint() => NormalizeOpenAICompatibleEndpoint(_apiChatEndpoint, VllmApiMode.ChatCompletions);

        protected static string NormalizeOpenAICompatibleEndpoint(string endpoint, VllmApiMode apiMode)
        {
            _ = Throw.IfNull(endpoint);

            endpoint = endpoint.Trim().TrimEnd('/');

            if (endpoint.Contains("{0}", StringComparison.Ordinal) || endpoint.Contains("{1}", StringComparison.Ordinal))
            {
                endpoint = endpoint
                    .Replace("{0}", "v1", StringComparison.Ordinal)
                    .TrimEnd('/');

                endpoint = ReplacePathPlaceholder(endpoint, GetEndpointPath(apiMode));
            }

            if (endpoint.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            {
                return apiMode switch
                {
                    VllmApiMode.AnthropicMessages => endpoint[..^"/chat/completions".Length] + "/messages",
                    VllmApiMode.Responses => endpoint[..^"/chat/completions".Length] + "/responses",
                    _ => endpoint,
                };
            }

            if (endpoint.EndsWith("/responses", StringComparison.OrdinalIgnoreCase))
            {
                return apiMode switch
                {
                    VllmApiMode.AnthropicMessages => endpoint[..^"/responses".Length] + "/messages",
                    VllmApiMode.ChatCompletions => endpoint[..^"/responses".Length] + "/chat/completions",
                    _ => endpoint,
                };
            }

            if (endpoint.EndsWith("/messages", StringComparison.OrdinalIgnoreCase))
            {
                return apiMode switch
                {
                    VllmApiMode.ChatCompletions => endpoint[..^"/messages".Length] + "/chat/completions",
                    VllmApiMode.Responses => endpoint[..^"/messages".Length] + "/responses",
                    _ => endpoint,
                };
            }

            if (endpoint.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            {
                return endpoint + apiMode switch
                {
                    VllmApiMode.AnthropicMessages => "/messages",
                    VllmApiMode.Responses => "/responses",
                    _ => "/chat/completions",
                };
            }

            return endpoint + apiMode switch
            {
                VllmApiMode.AnthropicMessages => "/v1/messages",
                VllmApiMode.Responses => "/v1/responses",
                _ => "/v1/chat/completions",
            };
        }

        private static string GetEndpointPath(VllmApiMode apiMode)
            => apiMode switch
            {
                VllmApiMode.AnthropicMessages => "messages",
                VllmApiMode.Responses => "responses",
                _ => "chat/completions",
            };

        private static string ReplacePathPlaceholder(string endpoint, string path)
        {
            const string placeholder = "{1}";
            var index = endpoint.IndexOf(placeholder, StringComparison.Ordinal);
            if (index < 0)
            {
                return endpoint;
            }

            var replacement = index > 0 && endpoint[index - 1] != '/'
                ? "/" + path
                : path;

            return endpoint.Replace(placeholder, replacement, StringComparison.Ordinal).TrimEnd('/');
        }

        protected virtual string GetResponsesEndpoint()
            => NormalizeOpenAICompatibleEndpoint(_apiChatEndpoint, VllmApiMode.Responses);

        protected virtual string GetAnthropicMessagesEndpoint()
            => NormalizeOpenAICompatibleEndpoint(_apiChatEndpoint, VllmApiMode.AnthropicMessages);

        protected virtual ChatResponseUpdate BuildTextUpdate(string responseId, string text, bool thinking)
        {
            return new ReasoningChatResponseUpdate
            {
                CreatedAt = DateTimeOffset.Now,
                ModelId = _metadata.DefaultModelId,
                ResponseId = responseId,
                Role = ChatRole.Assistant,
                Thinking = thinking,
                Contents = new List<AIContent> { new TextContent(text) }
            };
        }

        private protected virtual ChatResponseUpdate BuildToolCallUpdate(string responseId, VllmFunctionToolCall call, string? callId = null, string? reasoningContent = null)
        {
            var functionCallContent = ToFunctionCallContent(call, callId);
            if (!string.IsNullOrEmpty(reasoningContent))
            {
                functionCallContent.AdditionalProperties ??= [];
                functionCallContent.AdditionalProperties["reasoning_content"] = reasoningContent;
                functionCallContent.AdditionalProperties["anthropic_thinking"] = reasoningContent;
                functionCallContent.RawRepresentation = new Delta
                {
                    ReasoningContent = reasoningContent,
                    ToolCalls =
                    [
                        new VllmToolCall
                        {
                            Id = functionCallContent.CallId,
                            Type = "function",
                            Function = call
                        }
                    ]
                };
            }

            return new ChatResponseUpdate
            {
                CreatedAt = DateTimeOffset.Now,
                FinishReason = null,
                ModelId = _metadata.DefaultModelId,
                ResponseId = responseId,
                Role = ChatRole.Assistant,
                Contents = new List<AIContent> { functionCallContent }
            };
        }

        private static ChatFinishReason? ResolveStreamingFinishReason(ChatFinishReason? providerReason, bool emittedToolCalls)
            => emittedToolCalls && (providerReason is null || providerReason == ChatFinishReason.Stop)
                ? ChatFinishReason.ToolCalls
                : providerReason;

        private static bool HasStreamingContent(Delta? delta)
            => !string.IsNullOrEmpty(delta?.Content) ||
               !string.IsNullOrEmpty(delta?.ReasoningContent) ||
               !string.IsNullOrEmpty(delta?.Reasoning) ||
               delta?.ReasoningDetails is { Length: > 0 } ||
               delta?.ToolCalls is { Length: > 0 };

        private static bool IsSseNonDataLine(string line)
            => string.IsNullOrWhiteSpace(line) ||
               line.StartsWith(':') ||
               line.StartsWith("event:", StringComparison.OrdinalIgnoreCase) ||
               line.StartsWith("id:", StringComparison.OrdinalIgnoreCase) ||
               line.StartsWith("retry:", StringComparison.OrdinalIgnoreCase);

        private static ChatResponseUpdate BuildCompletionUpdate(string responseId, string? modelId, ChatFinishReason reason)
            => new()
            {
                CreatedAt = DateTimeOffset.Now,
                ModelId = modelId,
                ResponseId = responseId,
                Role = ChatRole.Assistant,
                FinishReason = reason,
                Contents = []
            };

        private ChatResponseUpdate BuildResponsesTextUpdate(string responseId, string modelId, string text, bool thinking)
        {
            return new ReasoningChatResponseUpdate
            {
                CreatedAt = DateTimeOffset.Now,
                ModelId = string.IsNullOrWhiteSpace(modelId) ? _metadata.DefaultModelId : modelId,
                ResponseId = responseId,
                Role = ChatRole.Assistant,
                Thinking = thinking,
                Contents = new List<AIContent> { new TextContent(text) }
            };
        }

        private static UsageDetails? ParseVllmChatResponseUsage(VllmChatResponse response)
        {
            return ParseSharedChatCompletionsUsage(response);
        }

        /// <summary>
        /// Non-streaming Chat Completions usage through the shared metering rules (missing counters stay null, <c>prompt_tokens_details.cached_tokens</c> is kept
        /// without being added again, invalid counters raise <see cref="InvalidOperationException"/>). Also used by derived clients that parse the response themselves.
        /// </summary>
        internal static UsageDetails? ParseSharedChatCompletionsUsage(VllmChatResponse? response)
        {
            if (response?.Usage is not { } usage)
            {
                return null;
            }

            var accumulator = new VllmCompletionUsageAccumulator("prompt_tokens_details.cached_tokens");
            accumulator.Merge(usage);
            return accumulator.ToUsageDetails();
        }

        private static UsageDetails? ParseVllmResponsesUsage(VllmResponsesUsage? usage)
        {
            if (usage is null)
            {
                return null;
            }

            var accumulator = new VllmCompletionUsageAccumulator("input_tokens_details.cached_tokens");
            accumulator.Merge(usage);
            return accumulator.ToUsageDetails();
        }

        private static UsageDetails? ParseVllmAnthropicUsage(VllmAnthropicUsage? usage)
        {
            if (usage is null)
            {
                return null;
            }

            var accumulator = new VllmAnthropicUsageAccumulator();
            accumulator.Merge(usage);
            return accumulator.ToUsageDetails();
        }

        /// <summary>
        /// The one usage update of a response: the same <see cref="UsageDetails"/> sits in the standard <see cref="UsageContent"/> (what <c>ToChatResponse()</c> and
        /// QRE aggregate) and in the legacy <see cref="UsageChatResponseUpdate.Usage"/> property. Only built once, after a normal termination.
        /// </summary>
        private static UsageChatResponseUpdate BuildFinalUsageUpdate(string responseId, string? modelId, UsageDetails usage)
            => new()
            {
                CreatedAt = DateTimeOffset.Now,
                ModelId = modelId,
                ResponseId = responseId,
                Role = ChatRole.Assistant,
                Contents = new List<AIContent> { new UsageContent(usage) },
                Usage = usage,
            };

        private static string GetAnthropicToolInputBuffer(JsonElement? input)
        {
            if (input is not JsonElement element || element.ValueKind == JsonValueKind.Null || element.ValueKind == JsonValueKind.Undefined)
            {
                return string.Empty;
            }

            if (element.ValueKind == JsonValueKind.Object && !element.EnumerateObject().Any())
            {
                return string.Empty;
            }

            return element.GetRawText();
        }

        private static string GetResponsesToolCallKey(string? itemId, int? outputIndex)
        {
            return !string.IsNullOrWhiteSpace(itemId)
                ? itemId
                : (outputIndex ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        protected static ChatFinishReason? ToFinishReason(string? reason) =>
            reason switch
            {
                null => null,
                "length" => ChatFinishReason.Length,
                "stop" => ChatFinishReason.Stop,
                _ => new ChatFinishReason(reason),
            };

        private static ChatFinishReason? ToResponsesFinishReason(string? status) =>
            status switch
            {
                null => null,
                "completed" => ChatFinishReason.Stop,
                "incomplete" => ChatFinishReason.Length,
                _ => new ChatFinishReason(status),
            };

        private static ChatFinishReason? ToAnthropicFinishReason(string? reason) =>
            reason switch
            {
                null => null,
                "end_turn" => ChatFinishReason.Stop,
                "max_tokens" => ChatFinishReason.Length,
                "tool_use" => ChatFinishReason.ToolCalls,
                "stop_sequence" => ChatFinishReason.Stop,
                _ => new ChatFinishReason(reason),
            };

        private protected virtual (ChatMessage Message, string Reasoning) FromVllmResponsesResponse(VllmResponsesResponse response)
        {
            var contents = new List<AIContent>();
            var reasoning = new System.Text.StringBuilder();

            foreach (var item in response.Output ?? [])
            {
                if (string.Equals(item.Type, "function_call", StringComparison.OrdinalIgnoreCase))
                {
                    contents.Add(ToFunctionCallContent(new VllmFunctionToolCall
                    {
                        Name = item.Name ?? string.Empty,
                        Arguments = item.Arguments ?? "{}"
                    }, item.CallId ?? item.Id));
                    continue;
                }

                if (string.Equals(item.Type, "reasoning", StringComparison.OrdinalIgnoreCase))
                {
                    int beforeLength = reasoning.Length;
                    foreach (var summary in item.Summary ?? [])
                    {
                        if (!string.IsNullOrEmpty(summary.Text))
                        {
                            reasoning.Append(summary.Text);
                        }
                    }

                    if (reasoning.Length == beforeLength)
                    {
                        foreach (var part in item.Content ?? [])
                        {
                            if ((string.Equals(part.Type, "reasoning_text", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(part.Type, "text", StringComparison.OrdinalIgnoreCase)) &&
                                !string.IsNullOrEmpty(part.Text))
                            {
                                reasoning.Append(part.Text);
                            }
                        }
                    }
                    continue;
                }

                foreach (var part in item.Content ?? [])
                {
                    if (string.Equals(part.Type, "output_text", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(part.Type, "text", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!string.IsNullOrEmpty(part.Text))
                        {
                            contents.Add(new TextContent(part.Text));
                        }
                    }
                }
            }

            if (contents.Count == 0 && !string.IsNullOrEmpty(response.OutputText))
            {
                contents.Add(new TextContent(response.OutputText));
            }

            return (new ChatMessage(ChatRole.Assistant, contents), reasoning.ToString());
        }

        private protected virtual (ChatMessage Message, string Reasoning) FromVllmAnthropicMessagesResponse(VllmAnthropicMessagesResponse response)
        {
            var contents = new List<AIContent>();
            var reasoning = new System.Text.StringBuilder();
            var replayBlocks = new List<JsonElement>();

            foreach (var block in response.Content ?? [])
            {
                if (string.Equals(block.Type, "text", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrEmpty(block.Text))
                    {
                        replayBlocks.Add(CreateAnthropicTextBlock(block.Text));
                    }

                    if (!string.IsNullOrEmpty(block.Text))
                    {
                        contents.Add(new TextContent(block.Text));
                    }
                }
                else if (string.Equals(block.Type, "thinking", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrEmpty(block.Thinking))
                    {
                        replayBlocks.Add(CreateAnthropicThinkingBlock(block.Thinking));
                        reasoning.Append(block.Thinking);
                    }
                }
                else if (string.Equals(block.Type, "tool_use", StringComparison.OrdinalIgnoreCase))
                {
                    var functionCall = ToFunctionCallContent(new VllmFunctionToolCall
                    {
                        Name = block.Name ?? string.Empty,
                        Arguments = block.Input?.GetRawText() ?? "{}"
                    }, block.Id);

                    if (reasoning.Length > 0)
                    {
                        functionCall.AdditionalProperties ??= [];
                        functionCall.AdditionalProperties["anthropic_thinking"] = reasoning.ToString();
                    }

                    replayBlocks.Add(CreateAnthropicToolUseBlock(
                        string.IsNullOrWhiteSpace(block.Id) ? Guid.NewGuid().ToString("N") : block.Id,
                        block.Name ?? string.Empty,
                        block.Input ?? JsonDocument.Parse("{}").RootElement.Clone()));

                    contents.Add(functionCall);
                }
            }

            return (new ChatMessage(ChatRole.Assistant, contents)
            {
                RawRepresentation = response,
                AdditionalProperties = replayBlocks.Count > 0 ? new AdditionalPropertiesDictionary { ["anthropic_content_blocks"] = replayBlocks.ToArray() } : null
            }, reasoning.ToString());
        }

        private protected virtual ChatMessage FromVllmMessage(VllmChatResponseMessage message, ChatOptions? options, string? finishReason = null)
        {
            var contents = new List<AIContent>();

            var hasToolCalls = message.ToolCalls?.Length > 0;
            var allowLegacyToolCallTextFallback = EnableLegacyToolCallTextFallback(options);
            var allowStructuredToolCallTextParsing = AllowsTextToolCallParsing(options);
            var allowToolCallParsing = allowLegacyToolCallTextFallback &&
                                       allowStructuredToolCallTextParsing;
            if (message.ToolCalls is { Length: > 0 } messageToolCalls)
            {
                var invalidToolCalls = messageToolCalls
                    .Where(tc => string.IsNullOrWhiteSpace(tc.Function?.Name))
                    .Select(tc => new
                    {
                        tc.Id,
                        ArgumentsLength = tc.Function?.Arguments?.ToString()?.Length ?? 0
                    })
                    .ToList();

                if (invalidToolCalls.Count > 0)
                {
                    throw new InvalidOperationException(
                        $"Provider returned {invalidToolCalls.Count} tool_calls with empty function.name in non-stream response. " +
                        $"Ids=[{string.Join(", ", invalidToolCalls.Select(x => x.Id ?? ""))}]");
                }

                foreach (var toolcall in messageToolCalls)
                {
                    contents.Add(ToFunctionCallContent(new VllmFunctionToolCall
                    {
                        Name = toolcall.Function?.Name ?? "",
                        Arguments = toolcall.Function?.Arguments?.ToString() ?? "{}"
                    }, toolcall.Id));
                }
            }

            if (message.Content != null)
            {
                var raw = message.Content;
                var afterToolCalls = raw;
                if (!hasToolCalls && allowStructuredToolCallTextParsing)
                {
                    var candidate = afterToolCalls;
                    if (ToolcallParser.TryExtractBareToolCallsJson(ref candidate, out var bareJsonCalls) &&
                        (IsToolCallFinishReason(finishReason) || AreKnownToolCalls(bareJsonCalls, options)))
                    {
                        afterToolCalls = candidate;
                        foreach (var call in bareJsonCalls)
                        {
                            contents.Add(ToFunctionCallContent(call));
                        }
                    }
                }

                if (!hasToolCalls && allowToolCallParsing && !string.IsNullOrEmpty(afterToolCalls))
                {
                    var tcList = ToolcallParser.ParseToolCalls(afterToolCalls, out afterToolCalls);

                    foreach (var call in tcList)
                    {
                        contents.Add(ToFunctionCallContent(call));
                    }

                    var (jsonPieces, rest) = ToolcallParser.SliceJsonFragments(afterToolCalls);
                    afterToolCalls = rest;

                    foreach (var json in jsonPieces)
                    {
                        var call = ToolcallParser.TryParseToolCallJson(json);
                        if (call != null)
                        {
                            contents.Add(ToFunctionCallContent(call));
                        }
                    }
                }

                var restText = contents.Count == 0 ? raw : afterToolCalls;

                restText = restText.Trim();
                var thinkIndex = restText.IndexOf("</think>", StringComparison.Ordinal);
                if (thinkIndex >= 0)
                {
                    restText = restText[(thinkIndex + 8)..].Trim();
                }

                if (!string.IsNullOrEmpty(restText))
                {
                    var shouldStripToolCallResidues = hasToolCalls
                        || contents.Any(c => c is FunctionCallContent)
                        || restText.Contains("<tool_call>", StringComparison.OrdinalIgnoreCase)
                        || restText.Contains("</tool_call>", StringComparison.OrdinalIgnoreCase);

                    var cleanedText = shouldStripToolCallResidues
                        ? ToolcallParser.StripToolCallResidues(restText)
                        : restText;
                    contents.Add(new TextContent(cleanedText));
                }
            }
            return new ChatMessage(new ChatRole(message.Role ?? "assistant"), contents)
            {
                RawRepresentation = message,
            };
        }

        // Bare calls are objects or arrays of objects. Until the next non-space
        // character arrives, a trailing '[' could start an array. A citation
        // like [1] or a Markdown link cannot, so resume streaming immediately.
        private static bool CouldContainBareToolCall(string text)
            => text.Contains('{') || text.AsSpan().TrimEnd().EndsWith("[");

        private static bool AllowsTextToolCallParsing(ChatOptions? options)
            => options?.ToolMode is not NoneChatToolMode &&
               options?.Tools is { Count: > 0 };

        private static bool IsToolCallFinishReason(string? finishReason)
            => string.Equals(finishReason, "tool_calls", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(finishReason, "tool_call", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(finishReason, "toolcall", StringComparison.OrdinalIgnoreCase);

        private static bool AreKnownToolCalls(IEnumerable<VllmFunctionToolCall> calls, ChatOptions? options)
        {
            if (options?.Tools is not { Count: > 0 } tools)
            {
                return false;
            }

            var toolNames = tools
                .OfType<AIFunction>()
                .Select(tool => tool.Name)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .ToHashSet(StringComparer.Ordinal);

            return toolNames.Count > 0 &&
                   calls.All(call => !string.IsNullOrWhiteSpace(call.Name) && toolNames.Contains(call.Name!));
        }

        private protected static FunctionCallContent ToFunctionCallContent(VllmFunctionToolCall function, string? callId = null)
        {
            if (string.IsNullOrWhiteSpace(function?.Name))
            {
                var argsLength = function?.Arguments?.Length ?? 0;
                throw new InvalidOperationException(
                    $"Cannot create FunctionCallContent: function name is empty. callId={callId ?? "(null)"}, argumentsLength={argsLength}.");
            }

            string id = callId ?? string.Empty;
            if (string.IsNullOrWhiteSpace(id))
            {
#if NET
                id = System.Security.Cryptography.RandomNumberGenerator.GetHexString(8);
#else
                id = Guid.NewGuid().ToString().Substring(0, 8);
#endif
            }
            var rawArguments = function.Arguments ?? string.Empty;
            if (string.IsNullOrWhiteSpace(rawArguments))
            {
                rawArguments = "{}";
                Trace.TraceWarning(
                    "[{0}] Tool call arguments is empty/whitespace; normalizing to {{}} for function '{1}' (callId={2}).",
                    "vllm",
                    function.Name,
                    id);
            }

            IDictionary<string, object?>? arguments;
            if (TryParseFunctionArgumentsAsObject(rawArguments, out arguments))
            {
                return new FunctionCallContent(id, function.Name, arguments);
            }

            var normalizedCandidates = BuildNormalizedToolArgumentCandidates(rawArguments);
            foreach (var candidate in normalizedCandidates)
            {
                if (TryParseFunctionArgumentsAsObject(candidate, out arguments))
                {
                    Trace.TraceWarning(
                        "[{0}] Tool call arguments required normalization for function '{1}' (callId={2}).",
                        "vllm",
                        function.Name,
                        id);
                    return new FunctionCallContent(id, function.Name, arguments);
                }
            }

            throw new InvalidOperationException(
                $"Cannot create FunctionCallContent: function arguments is not valid JSON. callId={id}, functionName={function.Name}, argumentsLength={rawArguments.Length}.");
        }

        private protected static bool TryParseFunctionArgumentsAsObject(string rawArguments, out IDictionary<string, object?> arguments)
        {
            arguments = new Dictionary<string, object?>();
            try
            {
                return VllmUtilities.TryParseObjectDictionary(rawArguments, out arguments);
            }
            catch (System.Text.Json.JsonException ex)
            {
                Trace.TraceWarning("[{0}] Tool call arguments JSON parse failed: {1}", "vllm", ex.Message);
                return false;
            }
        }

        private protected static IEnumerable<string> BuildNormalizedToolArgumentCandidates(string rawArguments)
        {
            var candidates = new List<string>();

            static void AddCandidate(List<string> list, string? candidate)
            {
                if (!string.IsNullOrWhiteSpace(candidate) && !list.Contains(candidate, StringComparer.Ordinal))
                {
                    list.Add(candidate);
                }
            }

            var trimmed = rawArguments.Trim();
            AddCandidate(candidates, trimmed);

            var wrapped = $"{{{trimmed.Trim(',')}}}";
            AddCandidate(candidates, wrapped);

            foreach (var baseCandidate in candidates.ToArray())
            {
                var fixedDanglingQuote = Regex.Replace(
                    baseCandidate,
                    @"(?<prefix>[{,]\s*)(?<key>[A-Za-z_][A-Za-z0-9_-]*)""\s*:",
                    "${prefix}\"${key}\":");
                AddCandidate(candidates, fixedDanglingQuote);

                var fixedUnquotedKeys = Regex.Replace(
                    fixedDanglingQuote,
                    @"(?<prefix>[{,]\s*)(?<key>[A-Za-z_][A-Za-z0-9_-]*)(?<suffix>\s*:)",
                    "${prefix}\"${key}\"${suffix}");
                AddCandidate(candidates, fixedUnquotedKeys);
            }

            var keyValueFragment = Regex.Match(trimmed, @"^\s*""?(?<key>[A-Za-z_][A-Za-z0-9_-]*)""?\s*:\s*(?<value>.+?)\s*$", RegexOptions.Singleline);
            if (keyValueFragment.Success)
            {
                var key = keyValueFragment.Groups["key"].Value;
                var value = keyValueFragment.Groups["value"].Value.Trim();
                if (!LooksLikeJsonValue(value))
                {
                    value = JsonSerializer.Serialize(value.Trim('"'), typeof(string), JsonContext.Default);
                }

                AddCandidate(candidates, $"{{\"{key}\":{value}}}");
            }

            AddCandidate(candidates, $"{{\"input\":{JsonSerializer.Serialize(trimmed, typeof(string), JsonContext.Default)}}}");
            return candidates;
        }

        private protected static bool LooksLikeJsonValue(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            value = value.Trim();
            return value.StartsWith("\"", StringComparison.Ordinal)
                   || value.StartsWith("{", StringComparison.Ordinal)
                   || value.StartsWith("[", StringComparison.Ordinal)
                   || value.Equals("true", StringComparison.OrdinalIgnoreCase)
                   || value.Equals("false", StringComparison.OrdinalIgnoreCase)
                   || value.Equals("null", StringComparison.OrdinalIgnoreCase)
                   || char.IsDigit(value[0])
                   || value[0] == '-';
        }

        private static bool IsMalformedToolCallProtocolException(InvalidOperationException ex)
        {
            var message = ex.Message ?? string.Empty;
            return message.Contains("empty function.name", StringComparison.OrdinalIgnoreCase)
                   || message.Contains("function name is empty", StringComparison.OrdinalIgnoreCase)
                   || message.Contains("function arguments is not valid JSON", StringComparison.OrdinalIgnoreCase)
                   || message.Contains("function arguments JSON root must be object", StringComparison.OrdinalIgnoreCase);
        }

        protected static JsonElement? ToVllmChatResponseFormat(ChatResponseFormat? format)
        {
            if (format is ChatResponseFormatJson jsonFormat)
            {
                return jsonFormat.Schema ?? _schemalessJsonResponseFormatValue;
            }

            return null;
        }

        protected static JsonElement? ToVllmOpenAIChatResponseFormat(ChatResponseFormat? format)
        {
            if (format is not ChatResponseFormatJson jsonFormat)
            {
                return null;
            }

            if (jsonFormat.Schema is JsonElement schema)
            {
                return JsonSerializer.SerializeToElement(
                    new VllmResponseFormat
                    {
                        Type = "json_schema",
                        JsonSchema = new VllmJsonSchemaResponseFormat
                        {
                            Name = string.IsNullOrWhiteSpace(jsonFormat.SchemaName) ? "response" : jsonFormat.SchemaName,
                            Description = string.IsNullOrWhiteSpace(jsonFormat.SchemaDescription) ? null : jsonFormat.SchemaDescription,
                            Schema = schema.Clone(),
                            Strict = true,
                        }
                    },
                    JsonContext.Default.VllmResponseFormat);
            }

            return JsonSerializer.SerializeToElement(
                new VllmResponseFormat
                {
                    Type = "json_object"
                },
                JsonContext.Default.VllmResponseFormat);
        }

        protected static JsonElement? ToVllmStructuredOutputs(ChatResponseFormat? format)
        {
            if (format is not ChatResponseFormatJson jsonFormat)
            {
                return null;
            }

            if (jsonFormat.Schema is JsonElement schema)
            {
                return JsonSerializer.SerializeToElement(
                    new VllmStructuredOutputs
                    {
                        Json = schema.Clone(),
                    },
                    JsonContext.Default.VllmStructuredOutputs);
            }

            return JsonSerializer.SerializeToElement(
                new VllmStructuredOutputs
                {
                    JsonObject = true,
                },
                JsonContext.Default.VllmStructuredOutputs);
        }

        private protected virtual IEnumerable<ChatMessage> PrepareMessagesWithSkills(IEnumerable<ChatMessage> messages, ChatOptions? options)
        {
            var messageList = messages.ToList();

            if (options is not VllmChatOptions vllmOptions)
            {
                return messageList;
            }

            if (!vllmOptions.EnableSkills && string.IsNullOrWhiteSpace(vllmOptions.SkillDirectoryPath))
            {
                return messageList;
            }

            // Inject built-in skill AIFunctions into options.Tools so that
            // FunctionInvokingChatClient can find and execute them.
            var skillsDir = GetEffectiveSkillsDirectory(vllmOptions.SkillDirectoryPath);
            if (Directory.Exists(skillsDir))
            {
                var builtInFunctions = CreateBuiltInSkillTools(skillsDir).ToList();
                if (builtInFunctions.Count > 0)
                {
                    vllmOptions.Tools ??= [];
                    foreach (var fn in builtInFunctions)
                    {
                        if (!vllmOptions.Tools.OfType<AIFunction>().Any(t => t.Name == fn.Name))
                        {
                            vllmOptions.Tools.Add(fn);
                        }
                    }
                }
            }

            var skillCatalog = LoadSkillCatalog(vllmOptions.SkillDirectoryPath);
            if (string.IsNullOrWhiteSpace(skillCatalog?.Instruction))
            {
                return messageList;
            }

            var skillInstruction = skillCatalog.Instruction;

            if (messageList.Count > 0 && messageList[0].Role == ChatRole.System)
            {
                var existingSystemText = string.Join(
                    "\n",
                    messageList[0].Contents.OfType<TextContent>().Select(tc => tc.Text).Where(static text => !string.IsNullOrWhiteSpace(text)));

                var mergedSystemText = string.IsNullOrWhiteSpace(existingSystemText)
                    ? skillInstruction
                    : $"{skillInstruction}\n\n{existingSystemText}";

                messageList[0] = new ChatMessage(ChatRole.System, mergedSystemText);
                return messageList;
            }

            return [new ChatMessage(ChatRole.System, skillInstruction), .. messageList];
        }

        private static SkillCatalog? LoadSkillCatalog(string? skillDirectoryPath)
        {
            var effectiveDirectory = string.IsNullOrWhiteSpace(skillDirectoryPath)
                ? Path.Combine(Directory.GetCurrentDirectory(), "skills")
                : Path.GetFullPath(skillDirectoryPath);

            return LoadSkillCatalogFromDirectory(effectiveDirectory);
        }

        private static SkillCatalog? LoadSkillCatalogFromDirectory(string effectiveDirectory)
        {
            try
            {
                if (!Directory.Exists(effectiveDirectory))
                {
                    return null;
                }

                var skillFiles = EnumerateSkillFiles(effectiveDirectory).ToArray();
                if (skillFiles.Length == 0)
                {
                    return null;
                }

                var lastWrite = skillFiles.Max(skill => File.GetLastWriteTimeUtc(skill.FullPath));

                if (_skillCatalogCache.TryGetValue(effectiveDirectory, out var cached)
                    && cached.timestamp >= lastWrite
                    && cached.catalog is not null)
                {
                    return cached.catalog;
                }

                var manifests = skillFiles
                    .Select(skill => TryLoadSkillManifest(skill.FullPath, skill.RelativePath))
                    .Where(skill => skill is not null)
                    .Cast<SkillManifest>()
                    .OrderBy(skill => skill.Name, StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                if (manifests.Length == 0)
                {
                    return null;
                }

                var catalog = new SkillCatalog(BuildSkillCatalogInstruction(manifests), manifests);
                _skillCatalogCache[effectiveDirectory] = (catalog, lastWrite);
                return catalog;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static IEnumerable<(string RelativePath, string FullPath)> EnumerateSkillFiles(string effectiveDirectory)
        {
            foreach (var file in Directory
                .EnumerateFiles(effectiveDirectory, "*.md", SearchOption.TopDirectoryOnly)
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                yield return (Path.GetFileName(file)!, file);
            }

            foreach (var dir in Directory.EnumerateDirectories(effectiveDirectory).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                var dirName = Path.GetFileName(dir);
                var skillMd = Path.Combine(dir, "SKILL.md");
                if (File.Exists(skillMd))
                {
                    yield return ($"{dirName}/SKILL.md", skillMd);
                    continue;
                }

                var skillMdLower = Path.Combine(dir, "skill.md");
                if (File.Exists(skillMdLower))
                {
                    yield return ($"{dirName}/skill.md", skillMdLower);
                }
            }
        }

        private static SkillManifest? TryLoadSkillManifest(string filePath, string relativePath)
        {
            try
            {
                var content = File.ReadAllText(filePath);
                if (string.IsNullOrWhiteSpace(content))
                {
                    return null;
                }

                var fallbackName = GetFallbackSkillName(filePath, relativePath);
                var descriptionSource = content;
                string? name = null;
                string? description = null;

                var frontMatterMatch = Regex.Match(
                    content,
                    @"\A---\s*\r?\n(?<frontmatter>[\s\S]*?)\r?\n---\s*(?:\r?\n)?(?<body>[\s\S]*)\z",
                    RegexOptions.CultureInvariant);

                if (frontMatterMatch.Success)
                {
                    var frontMatter = frontMatterMatch.Groups["frontmatter"].Value;
                    descriptionSource = frontMatterMatch.Groups["body"].Value;
                    name = TryGetFrontMatterValue(frontMatter, "name");
                    description = TryGetFrontMatterValue(frontMatter, "description");
                }

                name = string.IsNullOrWhiteSpace(name) ? fallbackName : name.Trim();
                description = string.IsNullOrWhiteSpace(description)
                    ? BuildFallbackSkillDescription(descriptionSource)
                    : NormalizeSkillDescription(description);

                if (string.IsNullOrWhiteSpace(description))
                {
                    description = $"Use this skill when the task relates to {name}.";
                }

                return new SkillManifest(name, description, Path.GetFileName(filePath)!, relativePath, filePath);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string GetFallbackSkillName(string filePath, string relativePath)
        {
            return Path.GetFileName(filePath).Equals("SKILL.md", StringComparison.OrdinalIgnoreCase)
                || Path.GetFileName(filePath).Equals("skill.md", StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileName(Path.GetDirectoryName(filePath)) ?? Path.GetFileNameWithoutExtension(relativePath)
                : Path.GetFileNameWithoutExtension(relativePath);
        }

        private static string? TryGetFrontMatterValue(string frontMatter, string key)
        {
            var match = Regex.Match(
                frontMatter,
                $@"^\s*{Regex.Escape(key)}\s*:\s*(?<value>.+?)\s*$",
                RegexOptions.Multiline | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

            if (!match.Success)
            {
                return null;
            }

            return match.Groups["value"].Value.Trim().Trim('\'', '"');
        }

        private static string? BuildFallbackSkillDescription(string content)
        {
            foreach (var rawLine in content.Split(["\r\n", "\n"], StringSplitOptions.None))
            {
                var line = rawLine.Trim();
                if (string.IsNullOrWhiteSpace(line)
                    || line == "---"
                    || line.StartsWith("```", StringComparison.Ordinal))
                {
                    continue;
                }

                if (line.StartsWith("#", StringComparison.Ordinal))
                {
                    line = line.TrimStart('#').Trim();
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                return NormalizeSkillDescription(line);
            }

            return null;
        }

        private static string NormalizeSkillDescription(string description)
        {
            var normalized = Regex.Replace(description.Trim(), @"\s+", " ");
            return normalized.Length <= 240 ? normalized : normalized[..237] + "...";
        }

        private static string BuildSkillCatalogInstruction(IEnumerable<SkillManifest> manifests)
        {
            var sections = manifests
                .Select(skill => $"## Skill: {skill.Name}\nDescription: {skill.Description}\nFile: {skill.RelativePath}")
                .ToArray();

            return $"""
                # Skills

                You have {sections.Length} skill(s) available from the local skills directory.
                Only the skill metadata below is loaded into context right now.
                Based on the user's question, first select the most relevant skill by name and description.
                When you need the full instructions for a skill, call ReadSkillFile with the skill name or file name to load that skill's markdown content.
                If no skill is relevant, answer the question directly without referencing any skill.
                If multiple skills are relevant, read the necessary skill files and combine their instructions.

                You also have built-in tools:
                - ListSkillFiles: Lists available skills with their names, descriptions, and file names.
                - ReadSkillFile: Reads the full markdown content of a specific skill on demand.

                {string.Join("\n\n", sections)}
                """;
        }

        private static SkillManifest? ResolveSkillManifest(string skillsDir, string identifier)
        {
            var normalizedIdentifier = identifier.Trim();
            if (string.IsNullOrWhiteSpace(normalizedIdentifier))
            {
                return null;
            }

            var catalog = LoadSkillCatalogFromDirectory(skillsDir);
            if (catalog?.Skills is not { Length: > 0 } skills)
            {
                return null;
            }

            return skills
                .Select(skill => new
                {
                    Skill = skill,
                    Score =
                        string.Equals(skill.RelativePath, normalizedIdentifier, StringComparison.OrdinalIgnoreCase) ? 0 :
                        string.Equals(skill.FileName, normalizedIdentifier, StringComparison.OrdinalIgnoreCase) ? 1 :
                        string.Equals(skill.Name, normalizedIdentifier, StringComparison.OrdinalIgnoreCase) ? 2 :
                        Path.GetFileNameWithoutExtension(skill.FileName).Equals(normalizedIdentifier, StringComparison.OrdinalIgnoreCase) ? 3 :
                        Path.GetDirectoryName(skill.RelativePath)?.Replace('\\', '/').TrimEnd('/').Equals(normalizedIdentifier, StringComparison.OrdinalIgnoreCase) == true ? 4 :
                        int.MaxValue
                })
                .Where(match => match.Score != int.MaxValue)
                .OrderBy(match => match.Score)
                .ThenBy(match => match.Skill.Name, StringComparer.OrdinalIgnoreCase)
                .Select(match => match.Skill)
                .FirstOrDefault();
        }

        private static bool TryGetPathUnderDirectory(string rootDirectory, string relativePath, out string fullPath)
        {
            fullPath = string.Empty;
            if (string.IsNullOrWhiteSpace(relativePath))
            {
                return false;
            }

            var normalizedRoot = Path.GetFullPath(rootDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var candidatePath = Path.GetFullPath(Path.Combine(normalizedRoot, relativePath));

            if (!candidatePath.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(candidatePath, normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            fullPath = candidatePath;
            return true;
        }

        /// <summary>
        /// Reads the explicit prompt-cache opt-in (<see cref="VllmAnthropicCacheControl.OptionKey"/>). Missing key or a <c>null</c> value → <c>null</c> (nothing is sent);
        /// anything but a <see cref="VllmAnthropicCacheControl"/> is rejected. The result is a defensive copy, so the caller's object is never referenced by the request.
        /// </summary>
        private static VllmAnthropicCacheControlRequest? ReadPromptCacheOption(ChatOptions? options)
        {
            if (options?.AdditionalProperties is not { } properties ||
                !properties.TryGetValue(VllmAnthropicCacheControl.OptionKey, out var value) ||
                value is null)
            {
                return null;
            }

            if (value is not VllmAnthropicCacheControl control)
            {
                throw new ArgumentException(
                    "ChatOptions.AdditionalProperties[\"anthropic.cache_control\"] must be null or a VllmAnthropicCacheControl instance; no request was sent.",
                    nameof(options));
            }

            if (control.Ttl is not (null or "5m" or "1h"))
            {
                throw new ArgumentException("The cache control ttl must be null, \"5m\" or \"1h\"; no request was sent.", nameof(options));
            }

            return new VllmAnthropicCacheControlRequest { Ttl = control.Ttl };
        }

        private protected virtual VllmOpenAIChatRequest ToVllmChatRequest(IEnumerable<ChatMessage> messages, ChatOptions? options, bool stream)
        {
            if (_apiMode != VllmApiMode.AnthropicMessages && ReadPromptCacheOption(options) is not null)
            {
                // 缓存配置只存在于原生 Anthropic Messages 请求；其它协议不能默默丢弃它。
                throw new NotSupportedException(
                    "Anthropic prompt caching (anthropic.cache_control) is supported only with VllmApiMode.AnthropicMessages; no request was sent.");
            }

            ValidateMessages(messages, options);

            VllmOpenAIChatRequest request = new()
            {
                Format = ToVllmChatResponseFormat(options?.ResponseFormat),
                ResponseFormat = ToVllmOpenAIChatResponseFormat(options?.ResponseFormat),
                Messages = PrepareMessagesWithSkills(messages, options).SelectMany(ToVllmChatRequestMessages).ToArray(),
                Model = options?.ModelId ?? _metadata.DefaultModelId ?? string.Empty,
                Stream = stream,
                StreamOptions = stream ? new VllmStreamOptions { IncludeUsage = true } : null,
                Tools = GetTools(options),
            };

            if (ToVllmStructuredOutputs(options?.ResponseFormat) is { } structuredOutputs)
            {
                request.ExtraBody ??= new Dictionary<string, object?>();
                request.ExtraBody["structured_outputs"] = structuredOutputs;
            }

            if (options?.ToolMode is AutoChatToolMode)
            {
                request.ToolChoice = "auto";
            }
            else if (options?.ToolMode is RequiredChatToolMode required)
            {
                if (string.IsNullOrEmpty(required.RequiredFunctionName))
                {
                    request.ToolChoice = "required";
                }
                else
                {
                    request.ToolChoice = new VllmOpenAIToolChoice
                    {
                        Type = "function",
                        Function = new VllmOpenAIToolChoiceFunction { Name = required.RequiredFunctionName }
                    };
                }
            }
            else if (options?.ToolMode is NoneChatToolMode)
            {
                request.ToolChoice = "none";
            }

            ApplyRequestOptions(request, options);
            return request;
        }

        private protected virtual VllmResponsesRequest ToVllmResponsesRequest(IEnumerable<ChatMessage> messages, ChatOptions? options, bool stream)
        {
            var chatRequest = ToVllmChatRequest(messages, options, stream);
            var responseRequest = new VllmResponsesRequest
            {
                Model = chatRequest.Model,
                Input = chatRequest.Messages.SelectMany(ToVllmResponsesInputItems).ToArray(),
                Stream = stream,
                Tools = chatRequest.Tools?.Select(tool => new VllmResponsesFunctionTool
                {
                    Type = tool.Type,
                    Name = tool.Function.Name,
                    Description = tool.Function.Description,
                    Parameters = tool.Function.Parameters,
                    Strict = tool.Function.Strict,
                }),
                ToolChoice = chatRequest.ToolChoice is VllmOpenAIToolChoice { Function: { } function }
                    ? new VllmResponsesFunctionToolChoice { Name = function.Name }
                    : chatRequest.ToolChoice,
                Text = chatRequest.ResponseFormat is { } format
                    ? new VllmResponsesTextOptions { Format = ToResponsesTextFormat(format) }
                    : null,
                Reasoning = chatRequest.Reasoning ?? (!string.IsNullOrWhiteSpace(chatRequest.ReasoningEffort)
                    ? new VllmReasoningOptions { Effort = chatRequest.ReasoningEffort }
                    : null),
                EnableThinking = chatRequest.EnableThinking,
                PreserveThinking = chatRequest.PreserveThinking,
                ChatTemplateKwargs = chatRequest.ChatTemplateKwargs,
                Temperature = chatRequest.Temperature ?? chatRequest.Options?.temperature,
                TopP = chatRequest.TopP ?? chatRequest.Options?.top_p,
                MaxOutputTokens = chatRequest.MaxCompletionTokens ?? chatRequest.MaxTokens,
            };

            if (chatRequest.ExtraBody is { Count: > 0 })
            {
                foreach (var pair in chatRequest.ExtraBody)
                {
                    if (responseRequest.Text?.Format is not null &&
                        string.Equals(pair.Key, "structured_outputs", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    responseRequest.ExtraBody ??= new Dictionary<string, object?>();
                    responseRequest.ExtraBody[pair.Key] = pair.Value;
                }
            }

            if (chatRequest.Options?.extra_body is { Count: > 0 })
            {
                responseRequest.ExtraBody ??= new Dictionary<string, object?>();
                foreach (var pair in chatRequest.Options.extra_body)
                {
                    responseRequest.ExtraBody[pair.Key] = pair.Value;
                }
            }

            return responseRequest;
        }

        private protected static VllmResponsesTextFormat ToResponsesTextFormat(JsonElement chatFormat)
        {
            var type = chatFormat.TryGetProperty("type", out var typeElement) ? typeElement.GetString() ?? "json_object" : "json_object";
            if (type == "json_schema" && chatFormat.TryGetProperty("json_schema", out var schema))
            {
                return new VllmResponsesTextFormat
                {
                    Type = "json_schema",
                    Name = schema.TryGetProperty("name", out var name) ? name.GetString() : null,
                    Description = schema.TryGetProperty("description", out var description) ? description.GetString() : null,
                    Schema = schema.TryGetProperty("schema", out var body) ? body.Clone() : null,
                    Strict = schema.TryGetProperty("strict", out var strict) && strict.ValueKind is JsonValueKind.True or JsonValueKind.False ? strict.GetBoolean() : null,
                };
            }

            return new VllmResponsesTextFormat { Type = type };
        }

        private protected virtual VllmAnthropicMessagesRequest ToVllmAnthropicMessagesRequest(IEnumerable<ChatMessage> messages, ChatOptions? options, bool stream)
        {
            var sonnet55 = VllmClaudeSonnet55.IsFamily(options?.ModelId ?? _metadata.DefaultModelId);
            if (sonnet55)
            {
                // Sonnet 5.5 签名块只能由本 SDK 的版本化不透明载体回放；其它来源的 ProtectedData 无法回放，发送前明确拒绝，不静默丢弃。
                messages = messages as IList<ChatMessage> ?? messages.ToList();
                RejectForeignReasoningProtectedData(messages);
            }

            var chatRequest = ToVllmChatRequest(messages, options, stream);
            var anthropicMessages = new List<VllmAnthropicMessage>();
            var system = new System.Text.StringBuilder();

            for (int i = 0; i < chatRequest.Messages.Length; i++)
            {
                var message = chatRequest.Messages[i];
                if (message.Role == "system")
                {
                    var systemText = ExtractPlainText(message);
                    if (!string.IsNullOrEmpty(systemText))
                    {
                        if (system.Length > 0)
                        {
                            system.AppendLine();
                        }
                        system.Append(systemText);
                    }
                    continue;
                }

                if (message.Role == "tool")
                {
                    var toolMessages = new List<VllmOpenAIChatRequestMessage>();
                    do
                    {
                        toolMessages.Add(chatRequest.Messages[i]);
                        i++;
                    }
                    while (i < chatRequest.Messages.Length && chatRequest.Messages[i].Role == "tool");

                    i--;
                    anthropicMessages.Add(ToVllmAnthropicToolResultMessage(toolMessages));
                    continue;
                }

                foreach (var anthropicMessage in ToVllmAnthropicMessages(message))
                {
                    anthropicMessages.Add(anthropicMessage);
                }
            }

            var anthropicToolChoice = ToVllmAnthropicToolChoice(chatRequest.ToolChoice);
            if (sonnet55 && anthropicToolChoice is { Type: "any" or "tool" })
            {
                // Sonnet 5.5 只支持 auto / none；强制工具（RequireAny / RequireSpecific）不改成 Auto，也不发出去换一个 400。
                throw new NotSupportedException(
                    "Claude Sonnet 5.5 supports only auto and none tool choice; forced tool use (required or a specific tool) is not supported and no request was sent.");
            }

            var request = new VllmAnthropicMessagesRequest
            {
                Model = chatRequest.Model,
                MaxTokens = chatRequest.MaxTokens ?? chatRequest.MaxCompletionTokens ?? options?.MaxOutputTokens ?? 8192,
                Messages = anthropicMessages.ToArray(),
                System = system.Length > 0 ? JsonSerializer.SerializeToElement(
                    new JsonElement[]
                    {
                        CreateAnthropicTextBlock(system.ToString())
                    },
                    typeof(JsonElement[]),
                    JsonContext.Default) : null,
                Stream = stream,
                Tools = chatRequest.Tools?.Select(ToVllmAnthropicTool),
                ToolChoice = anthropicToolChoice,
                Temperature = chatRequest.Temperature ?? chatRequest.Options?.temperature,
                TopP = chatRequest.TopP ?? chatRequest.Options?.top_p,
                OutputConfig = ToVllmAnthropicOutputConfig(options),
                CacheControl = ReadPromptCacheOption(options),
            };

            var thinkingType = GetAnthropicThinkingType(chatRequest, options);
            if (sonnet55)
            {
                // Sonnet 5.5：最低思考档是 between_tools（没有 upfront thinking）。关闭 → between_tools，启用 → adaptive，二者都只带 type；未指定则不发送。
                if (string.Equals(thinkingType, "enabled", StringComparison.OrdinalIgnoreCase))
                {
                    request.Thinking = new VllmAnthropicThinkingOptions { Type = "adaptive" };
                }
                else if (string.Equals(thinkingType, "disabled", StringComparison.OrdinalIgnoreCase))
                {
                    request.Thinking = new VllmAnthropicThinkingOptions { Type = "between_tools" };
                }
            }
            else if (string.Equals(thinkingType, "enabled", StringComparison.OrdinalIgnoreCase))
            {
                request.Thinking = new VllmAnthropicThinkingOptions
                {
                    Type = "enabled",
                    BudgetTokens = options?.MaxOutputTokens is int maxTokens ? Math.Min(Math.Max(maxTokens / 4, 1024), maxTokens) : null,
                };
            }
            else if (string.Equals(thinkingType, "disabled", StringComparison.OrdinalIgnoreCase))
            {
                request.Thinking = new VllmAnthropicThinkingOptions
                {
                    Type = "disabled",
                };
            }

            return request;
        }

        /// <summary>
        /// Maps <see cref="ChatOptions.ResponseFormat"/> to Anthropic <c>output_config.format</c>. A schema response format sends the schema unchanged as
        /// <c>{"type":"json_schema","schema":...}</c> (no OpenAI name/strict wrapper, no rewriting of the schema). Null and text send nothing.
        /// Plain JSON without a schema cannot be expressed by the Anthropic Messages API as strict structured output and is rejected before any request is sent.
        /// </summary>
        private protected virtual VllmAnthropicOutputConfig? ToVllmAnthropicOutputConfig(ChatOptions? options)
        {
            if (options?.ResponseFormat is not ChatResponseFormatJson jsonFormat)
            {
                return null;
            }

            if (jsonFormat.Schema is not { } schema || schema.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            {
                throw new NotSupportedException(
                    "The Anthropic Messages API supports structured output only with a JSON schema. " +
                    "ChatResponseFormat.Json without a schema is not supported; use ChatResponseFormat.ForJsonSchema(...) or remove the response format.");
            }

            return new VllmAnthropicOutputConfig
            {
                Format = new VllmAnthropicOutputFormat { Schema = schema },
            };
        }

        private static string? GetAnthropicThinkingType(VllmOpenAIChatRequest chatRequest, ChatOptions? options)
        {
            if (chatRequest.Reasoning?.Enabled == true ||
                !string.IsNullOrEmpty(chatRequest.Reasoning?.Effort) ||
                string.Equals(chatRequest.Thinking?.Type, "enabled", StringComparison.OrdinalIgnoreCase) ||
                chatRequest.EnableThinking == true ||
                TryGetBoolean(chatRequest.ChatTemplateKwargs, "enable_thinking") == true)
            {
                return "enabled";
            }

            if (chatRequest.Reasoning?.Enabled == false ||
                string.Equals(chatRequest.Thinking?.Type, "disabled", StringComparison.OrdinalIgnoreCase) ||
                chatRequest.EnableThinking == false ||
                TryGetBoolean(chatRequest.ChatTemplateKwargs, "enable_thinking") == false)
            {
                return "disabled";
            }

            return options is VllmChatOptions vllmOptions
                ? vllmOptions.ThinkingEnabled ? "enabled" : "disabled"
                : null;
        }

        private static bool? TryGetBoolean(IReadOnlyDictionary<string, object?>? values, string key)
        {
            if (values is null || !values.TryGetValue(key, out var value))
            {
                return null;
            }

            return value switch
            {
                bool boolValue => boolValue,
                JsonElement { ValueKind: JsonValueKind.True } => true,
                JsonElement { ValueKind: JsonValueKind.False } => false,
                string stringValue when bool.TryParse(stringValue, out var boolValue) => boolValue,
                _ => null
            };
        }

        private static VllmAnthropicMessage ToVllmAnthropicToolResultMessage(IEnumerable<VllmOpenAIChatRequestMessage> messages)
            => new()
            {
                Role = "user",
                Content = BuildAnthropicContentArray(messages.Select(message =>
                    CreateAnthropicToolResultBlock(message.ToolCallId ?? string.Empty, message.Content ?? string.Empty)).ToArray())
            };

        private static IEnumerable<VllmAnthropicMessage> ToVllmAnthropicMessages(VllmOpenAIChatRequestMessage message)
        {
            if (message.Role == "tool")
            {
                yield return ToVllmAnthropicToolResultMessage([message]);
                yield break;
            }

            if (message.AnthropicContentBlocks is { Length: > 0 } replayBlocks)
            {
                yield return new VllmAnthropicMessage
                {
                    Role = message.Role == "assistant" ? "assistant" : "user",
                    Content = BuildAnthropicContentArray(replayBlocks)
                };
                yield break;
            }

            var blocks = new List<JsonElement>();
            if (message.ContentParts is { Length: > 0 } contentParts)
            {
                foreach (var part in contentParts)
                {
                    if (!TryReadContentPart(part, out var partText, out var imageUrl))
                    {
                        continue;
                    }

                    if (!string.IsNullOrEmpty(partText))
                    {
                        blocks.Add(CreateAnthropicTextBlock(partText));
                    }
                    else if (!string.IsNullOrEmpty(imageUrl))
                    {
                        blocks.Add(TryParseDataUri(imageUrl, out var mediaType, out var base64Data)
                            ? CreateAnthropicImageBlock(base64Data, mediaType)
                            : CreateAnthropicImageUrlBlock(imageUrl));
                    }
                }
            }
            else
            {
                if (message.Content is { Length: > 0 } text)
                {
                    blocks.Add(CreateAnthropicTextBlock(text));
                }

                foreach (var image in message.Images ?? [])
                {
                    blocks.Add(CreateAnthropicImageBlock(image));
                }
            }

            foreach (var toolCall in message.ToolCalls ?? [])
            {
                if (string.IsNullOrWhiteSpace(toolCall.Function?.Name))
                {
                    continue;
                }

                blocks.Add(CreateAnthropicToolUseBlock(
                    string.IsNullOrWhiteSpace(toolCall.Id) ? Guid.NewGuid().ToString("N") : toolCall.Id,
                    toolCall.Function.Name,
                    ToJsonObjectElement(toolCall.Function.Arguments)));
            }

            yield return new VllmAnthropicMessage
            {
                Role = message.Role == "assistant" ? "assistant" : "user",
                Content = BuildAnthropicContentElement(blocks.ToArray())
            };
        }

        private static JsonElement ToJsonObjectElement(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return JsonDocument.Parse("{}").RootElement.Clone();
            }

            try
            {
                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.ValueKind == JsonValueKind.Object
                    ? doc.RootElement.Clone()
                    : JsonDocument.Parse("{}").RootElement.Clone();
            }
            catch (System.Text.Json.JsonException)
            {
                return JsonDocument.Parse("{}").RootElement.Clone();
            }
        }

        private static VllmAnthropicTool ToVllmAnthropicTool(VllmTool tool)
        {
            return new VllmAnthropicTool
            {
                Name = tool.Function.Name,
                Description = tool.Function.Description,
                InputSchema = tool.Function.Parameters,
                Strict = tool.Function.Strict,
            };
        }

        private static VllmAnthropicToolChoice? ToVllmAnthropicToolChoice(object? toolChoice)
        {
            return toolChoice switch
            {
                null => null,
                string value when value == "auto" => new VllmAnthropicToolChoice { Type = "auto" },
                string value when value == "required" => new VllmAnthropicToolChoice { Type = "any" },
                string value when value == "none" => new VllmAnthropicToolChoice { Type = "none" },
                _ => TryGetRequiredToolName(toolChoice) is { } name
                    ? new VllmAnthropicToolChoice { Type = "tool", Name = name }
                    : null,
            };
        }

        private static string? TryGetRequiredToolName(object toolChoice)
        {
            if (toolChoice is VllmOpenAIToolChoice openAiChoice &&
                !string.IsNullOrWhiteSpace(openAiChoice.Function?.Name))
            {
                return openAiChoice.Function.Name;
            }

            try
            {
                if (TryGetFunctionName(toolChoice, out var requiredToolName))
                {
                    return requiredToolName;
                }
            }
            catch (Exception)
            {
            }

            return null;
        }

        private static bool TryGetFunctionName(object toolChoice, out string? name)
        {
            name = null;

            if (toolChoice is JsonElement json)
            {
                if (json.ValueKind == JsonValueKind.Object &&
                    json.TryGetProperty("function", out var function) &&
                    function.TryGetProperty("name", out var nameElement) &&
                    nameElement.ValueKind == JsonValueKind.String)
                {
                    name = nameElement.GetString();
                }

                return !string.IsNullOrWhiteSpace(name);
            }

            if (toolChoice is IReadOnlyDictionary<string, object?> readOnlyDictionary &&
                TryGetFunctionName(readOnlyDictionary, out name))
            {
                return true;
            }

            if (toolChoice is IDictionary<string, object?> dictionary &&
                TryGetFunctionName(dictionary, out name))
            {
                return true;
            }

            return false;
        }

        private static bool TryGetFunctionName(IReadOnlyDictionary<string, object?> toolChoice, out string? name)
        {
            name = null;
            if (!toolChoice.TryGetValue("function", out var function))
            {
                return false;
            }

            return TryGetFunctionNameFromObject(function, out name);
        }

        private static bool TryGetFunctionNameFromObject(object? function, out string? name)
        {
            name = null;
            if (function is JsonElement json)
            {
                if (json.ValueKind == JsonValueKind.Object &&
                    json.TryGetProperty("name", out var nameElement) &&
                    nameElement.ValueKind == JsonValueKind.String)
                {
                    name = nameElement.GetString();
                }

                return !string.IsNullOrWhiteSpace(name);
            }

            if (function is IReadOnlyDictionary<string, object?> readOnlyDictionary &&
                readOnlyDictionary.TryGetValue("name", out var readOnlyName) &&
                readOnlyName is string readOnlyNameValue)
            {
                name = readOnlyNameValue;
                return !string.IsNullOrWhiteSpace(name);
            }

            if (function is IDictionary<string, object?> dictionary &&
                dictionary.TryGetValue("name", out var dictionaryName) &&
                dictionaryName is string dictionaryNameValue)
            {
                name = dictionaryNameValue;
                return !string.IsNullOrWhiteSpace(name);
            }

            return false;
        }

        private static IEnumerable<object> ToVllmResponsesInputItems(VllmOpenAIChatRequestMessage message)
        {
            if (message.Role == "tool")
            {
                yield return new VllmResponsesFunctionCallOutputInput
                {
                    CallId = message.ToolCallId ?? string.Empty,
                    Output = message.Content ?? string.Empty,
                };
                yield break;
            }

            var responsesContent = ToVllmResponsesMessageContent(message);
            if (responsesContent is not null || message.ToolCalls is not { Length: > 0 })
            {
                yield return new VllmResponsesMessageInput
                {
                    Role = message.Role,
                    Content = responsesContent,
                };
            }

            foreach (var toolCall in message.ToolCalls ?? [])
            {
                if (!string.IsNullOrWhiteSpace(toolCall.Function?.Name))
                {
                    yield return new VllmResponsesFunctionCallInput
                    {
                        Name = toolCall.Function.Name,
                        Arguments = toolCall.Function.Arguments ?? "{}",
                        CallId = string.IsNullOrWhiteSpace(toolCall.Id) ? Guid.NewGuid().ToString("N") : toolCall.Id,
                    };
                }
            }
        }

        private static object? ToVllmResponsesMessageContent(VllmOpenAIChatRequestMessage message)
        {
            if (message.ContentParts is { Length: > 0 } contentParts)
            {
                var mapped = new List<object>(contentParts.Length);
                foreach (var part in contentParts)
                {
                    if (!TryReadContentPart(part, out var partText, out var imageUrl))
                    {
                        continue;
                    }

                    if (!string.IsNullOrEmpty(partText))
                    {
                        mapped.Add(new VllmResponsesTextContentPart { Text = partText });
                    }
                    else if (!string.IsNullOrEmpty(imageUrl))
                    {
                        mapped.Add(new VllmResponsesImageContentPart { ImageUrl = imageUrl });
                    }
                }

                if (mapped.Count > 0)
                {
                    return mapped;
                }

                return string.IsNullOrEmpty(message.Content) ? null : message.Content;
            }

            if (message.Images is not { Count: > 0 })
            {
                return string.IsNullOrEmpty(message.Content) ? null : message.Content;
            }

            var parts = new List<object>();
            if (message.Content is { Length: > 0 } text)
            {
                parts.Add(new VllmResponsesTextContentPart { Text = text });
            }

            foreach (var image in message.Images)
            {
                parts.Add(new VllmResponsesImageContentPart { ImageUrl = $"data:image/png;base64,{image}" });
            }

            return parts;
        }

        private protected virtual IEnumerable<VllmOpenAIChatRequestMessage> ToVllmChatRequestMessages(ChatMessage content)
        {
            if (content.Role == ChatRole.Tool)
            {
                foreach (var item in content.Contents)
                {
                    if (item is FunctionResultContent frc)
                    {
                        string resultStr = frc.Result is string s
                            ? s
                            : JsonSerializer.Serialize(frc.Result,
                                  ToolCallJsonSerializerOptions.GetTypeInfo(typeof(object)));

                        yield return new VllmOpenAIChatRequestMessage
                        {
                            Role = "tool",
                            ToolCallId = frc.CallId,
                            Content = resultStr
                        };
                    }
                }
                yield break;
            }

            var toolCalls = new List<VllmToolCall>();
            var images = new List<string>();
            var sb = new System.Text.StringBuilder();

            foreach (var item in content.Contents)
            {
                if (item is DataContent dataContent && dataContent.HasTopLevelMediaType("image"))
                {
                    images.Add(Convert.ToBase64String(dataContent.Data
#if NET
                        .Span));
#else
                        .ToArray()));
#endif
                }
                else if (item is TextContent textContent)
                {
                    sb.Append(textContent.Text);
                }
                else if (item is FunctionCallContent fcc)
                {
                    toolCalls.Add(new VllmToolCall
                    {
                        Id = fcc.CallId,
                        Type = "function",
                        Function = new VllmFunctionToolCall
                        {
                            Name = fcc.Name,
                            Arguments = JsonSerializer.Serialize(
                                fcc.Arguments,
                                ToolCallJsonSerializerOptions.GetTypeInfo(typeof(IDictionary<string, object?>)))
                        }
                    });
                }
            }

            yield return new VllmOpenAIChatRequestMessage
            {
                Role = content.Role.Value,
                Content = sb.Length > 0 ? sb.ToString() : (toolCalls.Count > 0 ? string.Empty : null),
                ReasoningContent = GetAssistantReasoningContent(content),
                AnthropicContentBlocks = GetAnthropicAssistantContentBlocks(content),
                Images = images.Count > 0 ? images : null,
                ToolCalls = toolCalls.Count > 0 ? toolCalls.ToArray() : null
            };
        }

        private protected static object? GetAssistantReasoningContent(ChatMessage message)
        {
            if (!string.Equals(message.Role.Value, ChatRole.Assistant.Value, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (message.RawRepresentation is VllmChatResponseMessage rawMessage && rawMessage.ReasoningContent is not null)
            {
                return rawMessage.ReasoningContent;
            }

            if (message.RawRepresentation is VllmChatResponseMessage { Reasoning: { Length: > 0 } reasoning })
            {
                return reasoning;
            }

            if (message.AdditionalProperties is { } properties &&
                properties.TryGetValue("reasoning_content", out var reasoningContent) &&
                reasoningContent is not null)
            {
                return reasoningContent;
            }

            if (message.AdditionalProperties is { } reasoningProperties &&
                reasoningProperties.TryGetValue("reasoning", out var alternateReasoning) &&
                alternateReasoning is not null)
            {
                return alternateReasoning;
            }

            foreach (var content in message.Contents)
            {
                if (content.RawRepresentation is Delta delta)
                {
                    if (!string.IsNullOrEmpty(delta.ReasoningContent))
                    {
                        return delta.ReasoningContent;
                    }

                    if (!string.IsNullOrEmpty(delta.Reasoning))
                    {
                        return delta.Reasoning;
                    }
                }

                if (content.AdditionalProperties is { } contentProperties &&
                    contentProperties.TryGetValue("reasoning_content", out var contentReasoning) &&
                    contentReasoning is not null)
                {
                    return contentReasoning;
                }
            }

            return null;
        }

        private static JsonElement[]? GetAnthropicAssistantContentBlocks(ChatMessage message)
        {
            if (!string.Equals(message.Role.Value, ChatRole.Assistant.Value, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            // Sonnet 5.5：消息里只要有本 SDK 的版本化不透明推理项，就只按 Contents 顺序由它们还原原始 thinking / redacted_thinking JSON 块，
            // 优先于 RawRepresentation 与旧的重建路径（那些会丢 signature / 未知属性）。
            if (TryBuildOpaqueAssistantBlocks(message) is { } opaqueBlocks)
            {
                return opaqueBlocks;
            }

            if (message.RawRepresentation is VllmAnthropicMessagesResponse rawResponse && rawResponse.Content is { Length: > 0 } rawBlocks)
            {
                return ToAnthropicReplayBlocks(rawBlocks).ToArray();
            }

            if (message.AdditionalProperties is { } properties &&
                properties.TryGetValue("anthropic_content_blocks", out var contentBlocks) &&
                contentBlocks is JsonElement[] replayBlocks && replayBlocks.Length > 0)
            {
                return replayBlocks;
            }

            string? thinking = null;
            var blocks = new List<JsonElement>();

            foreach (var item in message.Contents)
            {
                if (thinking is null && item.AdditionalProperties is { } itemProperties &&
                    itemProperties.TryGetValue("anthropic_thinking", out var storedThinking) &&
                    storedThinking is string storedThinkingText &&
                    !string.IsNullOrWhiteSpace(storedThinkingText))
                {
                    thinking = storedThinkingText;
                }
            }

            if (!string.IsNullOrWhiteSpace(thinking))
            {
                blocks.Add(CreateAnthropicThinkingBlock(thinking));
            }

            bool hasFunctionCalls = message.Contents.OfType<FunctionCallContent>().Any();
            foreach (var item in message.Contents.OfType<TextContent>())
            {
                if (!string.IsNullOrWhiteSpace(item.Text))
                {
                    if (hasFunctionCalls &&
                        !string.IsNullOrWhiteSpace(thinking) &&
                        string.Equals(item.Text, thinking, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    blocks.Add(CreateAnthropicTextBlock(item.Text));
                }
            }

            foreach (var item in message.Contents.OfType<FunctionCallContent>())
            {
                blocks.Add(CreateAnthropicToolUseBlock(
                    string.IsNullOrWhiteSpace(item.CallId) ? Guid.NewGuid().ToString("N") : item.CallId,
                    item.Name,
                    JsonSerializer.SerializeToElement(item.Arguments, AIJsonUtilities.DefaultOptions.GetTypeInfo(typeof(IDictionary<string, object?>)))));
            }

            return blocks.Count > 0 && (!string.IsNullOrWhiteSpace(thinking) || blocks.Any(IsAnthropicToolUseBlock))
                ? blocks.ToArray()
                : null;
        }

        /// <summary>
        /// Sonnet 5.5 outbound rebuild. Returns null when the message has no versioned opaque reasoning item (the legacy path then applies unchanged).
        /// Opaque items become their original block JSON; display-only reasoning items (no ProtectedData) never become thinking blocks; consecutive text is
        /// one text block; tool calls become tool_use blocks; everything keeps the order of <see cref="ChatMessage.Contents"/>.
        /// An opaque item that is malformed, truncated or of another version, or any other non-empty ProtectedData in such a message, is rejected.
        /// </summary>
        private static JsonElement[]? TryBuildOpaqueAssistantBlocks(ChatMessage message)
        {
            var hasOpaque = false;
            foreach (var item in message.Contents)
            {
                if (item is TextReasoningContent reasoning && VllmClaudeSonnet55.IsOpaque(reasoning.ProtectedData))
                {
                    hasOpaque = true;
                    break;
                }
            }

            if (!hasOpaque)
            {
                return null;
            }

            var blocks = new List<JsonElement>();
            var text = new System.Text.StringBuilder();

            void FlushText()
            {
                if (text.Length > 0)
                {
                    blocks.Add(CreateAnthropicTextBlock(text.ToString()));
                    text.Clear();
                }
            }

            foreach (var item in message.Contents)
            {
                switch (item)
                {
                    case TextReasoningContent reasoning when !string.IsNullOrEmpty(reasoning.ProtectedData):
                        FlushText();
                        blocks.Add(VllmClaudeSonnet55.Decode(reasoning.ProtectedData!));
                        break;
                    case TextReasoningContent:
                        // 展示副本：只用于显示，绝不重建为 thinking 块。
                        break;
                    case TextContent textContent:
                        if (!string.IsNullOrEmpty(textContent.Text))
                        {
                            text.Append(textContent.Text);
                        }

                        break;
                    case FunctionCallContent call:
                        FlushText();
                        blocks.Add(CreateAnthropicToolUseBlock(
                            string.IsNullOrWhiteSpace(call.CallId) ? Guid.NewGuid().ToString("N") : call.CallId,
                            call.Name,
                            JsonSerializer.SerializeToElement(
                                call.Arguments ?? new Dictionary<string, object?>(),
                                AIJsonUtilities.DefaultOptions.GetTypeInfo(typeof(IDictionary<string, object?>)))));
                        break;
                }
            }

            FlushText();
            return blocks.ToArray();
        }

        private static void RejectForeignReasoningProtectedData(IEnumerable<ChatMessage> messages)
        {
            foreach (var message in messages)
            {
                if (!string.Equals(message.Role.Value, ChatRole.Assistant.Value, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (var item in message.Contents)
                {
                    if (item is TextReasoningContent reasoning &&
                        !string.IsNullOrEmpty(reasoning.ProtectedData) &&
                        !VllmClaudeSonnet55.IsOpaque(reasoning.ProtectedData))
                    {
                        throw new NotSupportedException(
                            "An assistant reasoning item carries ProtectedData that is not an Anthropic block produced by this SDK and cannot be replayed to Claude Sonnet 5.5.");
                    }
                }
            }
        }

        private static IEnumerable<JsonElement> ToAnthropicReplayBlocks(IEnumerable<VllmAnthropicContentBlock> blocks)
        {
            foreach (var block in blocks)
            {
                if (string.Equals(block.Type, "thinking", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(block.Thinking))
                {
                    yield return CreateAnthropicThinkingBlock(block.Thinking);
                }
                else if (string.Equals(block.Type, "text", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(block.Text))
                {
                    yield return CreateAnthropicTextBlock(block.Text);
                }
                else if (string.Equals(block.Type, "tool_use", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(block.Name))
                {
                    yield return CreateAnthropicToolUseBlock(
                        string.IsNullOrWhiteSpace(block.Id) ? Guid.NewGuid().ToString("N") : block.Id,
                        block.Name,
                        block.Input ?? JsonDocument.Parse("{}").RootElement.Clone());
                }
            }
        }

        private static JsonElement CreateAnthropicThinkingBlock(string thinking)
            => JsonSerializer.SerializeToElement(new VllmAnthropicThinkingBlock
            {
                Thinking = thinking
            }, typeof(VllmAnthropicThinkingBlock), JsonContext.Default);

        private static JsonElement CreateAnthropicTextBlock(string text)
            => JsonSerializer.SerializeToElement(new VllmAnthropicTextBlock
            {
                Text = text
            }, typeof(VllmAnthropicTextBlock), JsonContext.Default);

        private static JsonElement CreateAnthropicImageBlock(string data, string mediaType = "image/png")
            => JsonSerializer.SerializeToElement(new VllmAnthropicImageBlock
            {
                Source = new VllmAnthropicImageSource
                {
                    MediaType = mediaType,
                    Data = data
                }
            }, typeof(VllmAnthropicImageBlock), JsonContext.Default);

        private static JsonElement CreateAnthropicImageUrlBlock(string url)
            => JsonSerializer.SerializeToElement(new VllmAnthropicImageBlock
            {
                Source = new VllmAnthropicImageSource
                {
                    Type = "url",
                    MediaType = null,
                    Url = url
                }
            }, typeof(VllmAnthropicImageBlock), JsonContext.Default);

        private static string? ExtractPlainText(VllmOpenAIChatRequestMessage message)
        {
            if (!string.IsNullOrEmpty(message.Content) || message.ContentParts is not { Length: > 0 } parts)
            {
                return message.Content;
            }

            var sb = new System.Text.StringBuilder();
            foreach (var part in parts)
            {
                if (TryReadContentPart(part, out var text, out _) && !string.IsNullOrEmpty(text))
                {
                    sb.Append(text);
                }
            }

            return sb.Length > 0 ? sb.ToString() : null;
        }

        private static bool TryReadContentPart(JsonElement part, out string? text, out string? imageUrl)
        {
            text = null;
            imageUrl = null;
            if (part.ValueKind != JsonValueKind.Object ||
                !part.TryGetProperty("type", out var typeProp) ||
                typeProp.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var type = typeProp.GetString();
            if (string.Equals(type, "text", StringComparison.Ordinal))
            {
                if (part.TryGetProperty("text", out var textProp) && textProp.ValueKind == JsonValueKind.String)
                {
                    text = textProp.GetString();
                    return true;
                }

                return false;
            }

            if (string.Equals(type, "image_url", StringComparison.Ordinal) &&
                part.TryGetProperty("image_url", out var urlObj) &&
                urlObj.ValueKind == JsonValueKind.Object &&
                urlObj.TryGetProperty("url", out var urlProp) &&
                urlProp.ValueKind == JsonValueKind.String)
            {
                imageUrl = urlProp.GetString();
                return !string.IsNullOrEmpty(imageUrl);
            }

            return false;
        }

        private static bool TryParseDataUri(string uri, out string mediaType, out string base64Data)
        {
            mediaType = "image/png";
            base64Data = string.Empty;
            if (!uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var markerIndex = uri.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase);
            if (markerIndex < 0)
            {
                return false;
            }

            var parsedMediaType = uri.Substring(5, markerIndex - 5).Trim();
            if (!string.IsNullOrEmpty(parsedMediaType))
            {
                mediaType = parsedMediaType;
            }

            base64Data = uri[(markerIndex + ";base64,".Length)..];
            return base64Data.Length > 0;
        }

        private static bool IsAnthropicToolUseBlock(JsonElement block)
            => block.ValueKind == JsonValueKind.Object
               && block.TryGetProperty("type", out var type)
               && string.Equals(type.GetString(), "tool_use", StringComparison.OrdinalIgnoreCase);

        private static bool IsAnthropicTextBlock(JsonElement block)
            => block.ValueKind == JsonValueKind.Object
               && block.TryGetProperty("type", out var type)
               && string.Equals(type.GetString(), "text", StringComparison.OrdinalIgnoreCase)
               && block.TryGetProperty("text", out var text)
               && text.ValueKind == JsonValueKind.String;

        private static JsonElement BuildAnthropicContentElement(JsonElement[] blocks)
        {
            if (blocks.Length == 1 && IsAnthropicTextBlock(blocks[0]))
            {
                return JsonSerializer.SerializeToElement(
                    blocks[0].GetProperty("text").GetString(),
                    typeof(string),
                    JsonContext.Default);
            }

            return BuildAnthropicContentArray(blocks);
        }

        private static JsonElement BuildAnthropicContentArray(JsonElement[] blocks)
            => JsonSerializer.SerializeToElement(blocks, typeof(JsonElement[]), JsonContext.Default);

        private static JsonElement CreateAnthropicToolUseBlock(string id, string name, JsonElement input)
            => JsonSerializer.SerializeToElement(new VllmAnthropicToolUseBlock
            {
                Id = id,
                Name = name,
                Input = input
            }, typeof(VllmAnthropicToolUseBlock), JsonContext.Default);

        private static JsonElement CreateAnthropicToolResultBlock(string toolUseId, string content)
            => JsonSerializer.SerializeToElement(new VllmAnthropicToolResultBlock
            {
                ToolUseId = toolUseId,
                Content = content
            }, typeof(VllmAnthropicToolResultBlock), JsonContext.Default);

        private protected virtual IEnumerable<VllmTool>? GetTools(ChatOptions? options)
        {
            // 默认 None 模式不发工具定义；显式开关下保留定义，让请求前缀与之前的轮次一致。
            var keepWhenNone = VllmToolDeclarations.KeepWhenToolModeNone(options);
            return (options?.ToolMode is not NoneChatToolMode || keepWhenNone) && options?.Tools is { Count: > 0 } tools
                ? tools.OfType<AIFunction>().Select(ToVllmTool)
                : null;
        }

        private protected virtual void ApplyRequestOptions(VllmOpenAIChatRequest request, ChatOptions? options)
        {
            if (options?.Temperature is float temperature)
            {
                (request.Options ??= new()).temperature = temperature;
            }

            if (options?.TopP is float topP)
            {
                (request.Options ??= new()).top_p = topP;
            }

            if (options?.MaxOutputTokens is int maxTokens)
            {
                request.MaxTokens = maxTokens;
            }

            ApplyProfileRequestOptions(request, options);
        }

        private void ApplyProfileRequestOptions(VllmOpenAIChatRequest request, ChatOptions? options)
        {
            if (_profile is null)
            {
                return;
            }

            MergeExtraBodyDefaults(request, _profile.ExtraBody);
            ApplyProfileThinkingOptions(request, options);
            ApplyTopLevelGenerationOptions(request);
        }

        private static void MergeExtraBodyDefaults(VllmOpenAIChatRequest request, IReadOnlyDictionary<string, object?>? defaults)
        {
            if (defaults is not { Count: > 0 })
            {
                return;
            }

            request.ExtraBody ??= new Dictionary<string, object?>();
            foreach (var pair in defaults)
            {
                request.ExtraBody.TryAdd(pair.Key, pair.Value);
            }
        }

        private void ApplyProfileThinkingOptions(VllmOpenAIChatRequest request, ChatOptions? options)
        {
            if (_profile is not { ThinkingParameter: not VllmCompatibleThinkingParameter.None } profile ||
                options is not VllmChatOptions vllmOptions)
            {
                return;
            }

            switch (profile.ThinkingParameter)
            {
                case VllmCompatibleThinkingParameter.TopLevelThinkingType:
                    request.Thinking ??= new VllmThinkingOptions
                    {
                        Type = vllmOptions.ThinkingEnabled ? profile.ThinkingEnabledValue : profile.ThinkingDisabledValue
                    };
                    break;

                case VllmCompatibleThinkingParameter.TopLevelEnableThinking:
                    request.EnableThinking ??= vllmOptions.ThinkingEnabled;
                    break;

                case VllmCompatibleThinkingParameter.ChatTemplateEnableThinking:
                    request.ChatTemplateKwargs ??= new Dictionary<string, object?>();
                    request.ChatTemplateKwargs.TryAdd("enable_thinking", vllmOptions.ThinkingEnabled);
                    break;

                case VllmCompatibleThinkingParameter.ExtraBodyThinkingType:
                    request.ExtraBody ??= new Dictionary<string, object?>();
                    request.ExtraBody.TryAdd("thinking", new Dictionary<string, object?>
                    {
                        ["type"] = vllmOptions.ThinkingEnabled ? profile.ThinkingEnabledValue : profile.ThinkingDisabledValue
                    });
                    break;

                case VllmCompatibleThinkingParameter.ReasoningEnabled:
                    request.Reasoning ??= new VllmReasoningOptions { Enabled = vllmOptions.ThinkingEnabled };
                    break;

                case VllmCompatibleThinkingParameter.ReasoningEffort:
                    if (vllmOptions.ThinkingEnabled)
                    {
                        request.Reasoning ??= new VllmReasoningOptions { Effort = profile.ReasoningEffort };
                    }
                    break;
            }
        }

        private void ApplyTopLevelGenerationOptions(VllmOpenAIChatRequest request)
        {
            if (_profile is not { UseTopLevelGenerationOptions: true })
            {
                return;
            }

            if (request.MaxTokens is int maxTokens && _profile.UseMaxCompletionTokens)
            {
                request.MaxCompletionTokens ??= maxTokens;
                request.MaxTokens = null;
            }

            if (request.Options?.temperature is float temperature)
            {
                request.Temperature ??= temperature;
                request.Options.temperature = null;
            }

            if (request.Options?.top_p is float topP)
            {
                request.TopP ??= topP;
                request.Options.top_p = null;
            }

            if (request.Options is { temperature: null, top_p: null, top_k: null, extra_body: null })
            {
                request.Options = null;
            }
        }

        protected virtual void ValidateMessages(IEnumerable<ChatMessage> messages, ChatOptions? options)
        {
        }

        private static VllmTool ToVllmTool(AIFunction function)
        {
            return new()
            {
                Type = "function",
                Function = new VllmFunctionTool
                {
                    Name = function.Name,
                    Description = function.Description,
                    Parameters = JsonSerializer.Deserialize(function.JsonSchema, JsonContext.Default.VllmFunctionToolParameters)!,
                    Strict = VllmToolStrictness.Read(function),
                }
            };
        }

        private static string GetEffectiveSkillsDirectory(string? skillDirectoryPath)
        {
            return string.IsNullOrWhiteSpace(skillDirectoryPath)
                ? Path.Combine(Directory.GetCurrentDirectory(), "skills")
                : Path.GetFullPath(skillDirectoryPath);
        }

        private static IEnumerable<AIFunction> CreateBuiltInSkillTools(string skillsDir)
        {
            yield return AIFunctionFactory.Create(
                [Description("List all available skill files (.md) in the skills directory, including subdirectory skills.")]
                () =>
                {
                    if (!Directory.Exists(skillsDir))
                    {
                        return "No skills directory found.";
                    }

                    var manifests = LoadSkillCatalogFromDirectory(skillsDir)?.Skills;
                    return manifests is { Length: > 0 }
                        ? string.Join(
                            "\n",
                            manifests.Select(skill => $"{skill.Name} | {skill.RelativePath} | {skill.Description}"))
                        : "No skill files found.";
                },
                "ListSkillFiles",
                "List available skills with their names, descriptions, and file names.");

            yield return AIFunctionFactory.Create(
                [Description("Read the full content of a specific skill file. For top-level files, use filename directly. For subdirectory skills, use 'dirname/SKILL.md' format.")]
                ([Description("The name of the skill file to read")] string? fileName = null) =>
                {
                    if (string.IsNullOrWhiteSpace(fileName))
                    {
                        return "Error: No filename provided.";
                    }
                    var manifest = ResolveSkillManifest(skillsDir, fileName);
                    if (manifest is not null)
                    {
                        return File.ReadAllText(manifest.FullPath);
                    }

                    if (!TryGetPathUnderDirectory(skillsDir, fileName, out var filePath))
                    {
                        return $"File '{fileName}' not found.";
                    }

                    if (!File.Exists(filePath))
                    {
                        var subDirSkill = Path.Combine(filePath, "SKILL.md");
                        if (File.Exists(subDirSkill))
                        {
                            return File.ReadAllText(subDirSkill);
                        }

                        var subDirSkillLower = Path.Combine(filePath, "skill.md");
                        if (File.Exists(subDirSkillLower))
                        {
                            return File.ReadAllText(subDirSkillLower);
                        }
                        return $"File '{fileName}' not found.";
                    }

                    return File.ReadAllText(filePath);
                },
                "ReadSkillFile",
                "Read the full content of a specific skill file. For top-level files, use filename directly. For subdirectory skills, use directory name.");

            yield return AIFunctionFactory.Create(
                [Description("Create or overwrite a skill file. The content should be the full markdown content of the skill.")]
                (string fileName, string content) =>
                {
                    if (string.IsNullOrWhiteSpace(fileName))
                    {
                        return "Error: No filename provided.";
                    }
                    if (string.IsNullOrWhiteSpace(content))
                    {
                        return "Error: No content provided.";
                    }

                    try
                    {
                        if (!TryGetPathUnderDirectory(skillsDir, fileName, out var filePath))
                        {
                            return $"Error creating skill file: '{fileName}' is outside the skills directory.";
                        }

                        var directory = Path.GetDirectoryName(filePath);
                        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                        {
                            Directory.CreateDirectory(directory);
                        }

                        File.WriteAllText(filePath, content);
                        
                        // Invalidate cache for this directory so the new skill is picked up immediately
                        _skillCatalogCache.TryRemove(skillsDir, out _);

                        return $"Skill file '{fileName}' created successfully.";
                    }
                    catch (Exception ex)
                    {
                        return $"Error creating skill file: {ex.Message}";
                    }
                },
                "CreateSkillFile",
                "Create a new skill file with the specified content.");
        }
    }
}
