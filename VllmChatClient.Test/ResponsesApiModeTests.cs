using Microsoft.Extensions.AI;
using System.Net;
using System.Text;
using System.Text.Json;

namespace VllmChatClient.Test;

public class ResponsesApiModeTests
{
    [Fact]
    public async Task BaseClient_ResponsesMode_ShouldPostToResponsesEndpoint()
    {
        string? requestJson = null;
        Uri? requestUri = null;
        var handler = new CaptureHttpMessageHandler(async request =>
        {
            requestUri = request.RequestUri;
            requestJson = request.Content is null ? null : await request.Content.ReadAsStringAsync();

            return JsonResponse("""
                {
                  "id": "resp-1",
                  "object": "response",
                  "created_at": 1,
                  "status": "completed",
                  "model": "test-model",
                  "output": [
                    {
                      "id": "msg-1",
                      "type": "message",
                      "role": "assistant",
                      "content": [{ "type": "output_text", "text": "hello" }]
                    }
                  ],
                  "usage": { "input_tokens": 2, "output_tokens": 3, "total_tokens": 5 }
                }
                """);
        });

        using var httpClient = new HttpClient(handler);
        using var client = new TestVllmChatClient("http://localhost:8000/{0}/{1}", httpClient, VllmApiMode.Responses);

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        Assert.Equal("/v1/responses", requestUri?.AbsolutePath);
        Assert.Equal("hello", response.Text);
        Assert.Equal(2, response.Usage?.InputTokenCount);
        Assert.NotNull(requestJson);

        using var doc = JsonDocument.Parse(requestJson!);
        var root = doc.RootElement;
        Assert.Equal("test-model", root.GetProperty("model").GetString());
        Assert.False(root.GetProperty("stream").GetBoolean());
        Assert.Equal("hi", root.GetProperty("input")[0].GetProperty("content").GetString());
    }

    [Fact]
    public async Task BaseClient_ResponsesMode_ShouldParseFunctionCallOutput()
    {
        Uri? requestUri = null;
        var handler = new CaptureHttpMessageHandler(request =>
        {
            requestUri = request.RequestUri;
            return Task.FromResult(JsonResponse("""
            {
              "id": "resp-2",
              "object": "response",
              "created_at": 1,
              "status": "completed",
              "model": "test-model",
              "output": [
                {
                  "id": "fc-1",
                  "type": "function_call",
                  "name": "GetWeather",
                  "call_id": "call-1",
                  "arguments": "{\"city\":\"Singapore\"}"
                }
              ]
            }
            """));
        });

        using var httpClient = new HttpClient(handler);
        using var client = new TestVllmChatClient("http://localhost:8000/v1", httpClient, VllmApiMode.Responses);

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "weather")]);
        var call = Assert.IsType<FunctionCallContent>(Assert.Single(response.Messages[0].Contents));

        Assert.Equal("/v1/responses", requestUri?.AbsolutePath);
        Assert.Equal("GetWeather", call.Name);
        Assert.Equal("call-1", call.CallId);
        Assert.Equal(ChatFinishReason.ToolCalls, response.FinishReason);
    }

    [Fact]
    public async Task BaseClient_ResponsesModeStreaming_ShouldReadSemanticEvents()
    {
        var handler = new CaptureHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """
                data: {"type":"response.created","sequence_number":0,"response":{"id":"resp-stream","model":"test-model","created_at":1}}

                data: {"type":"response.output_text.delta","sequence_number":1,"item_id":"msg-1","output_index":0,"content_index":0,"delta":"hel"}

                data: {"type":"response.output_text.delta","sequence_number":2,"item_id":"msg-1","output_index":0,"content_index":0,"delta":"lo"}

                data: {"type":"response.completed","sequence_number":3,"response":{"id":"resp-stream","model":"test-model","created_at":1,"status":"completed","usage":{"input_tokens":1,"output_tokens":2,"total_tokens":3}}}

                data: [DONE]

                """,
                Encoding.UTF8,
                "text/event-stream")
        }));

        using var httpClient = new HttpClient(handler);
        using var client = new TestVllmChatClient("http://localhost:8000/{0}/{1}", httpClient, VllmApiMode.Responses);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            updates.Add(update);
        }

        Assert.Equal("hello", string.Concat(updates.SelectMany(u => u.Contents).OfType<TextContent>().Select(c => c.Text)));
        Assert.Contains(updates, u => u is UsageChatResponseUpdate usage && usage.Usage?.TotalTokenCount == 3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BaseClient_And_Qwen3Next_ResponsesMode_JsonObject_ShouldSendTextFormatAndOmitResponseFormat(bool stream)
    {
        var nonStreamPayload = """
            {"id":"resp-json","object":"response","created_at":1,"status":"completed","model":"qwen4-35b-a3b","output":[{"id":"msg-1","type":"message","role":"assistant","content":[{"type":"output_text","text":"{\"ok\":true}"}]}]}
            """;
        var streamPayload = """
            data: {"type":"response.created","sequence_number":0,"response":{"id":"resp-json","model":"qwen4-35b-a3b","created_at":1}}

            data: {"type":"response.output_text.delta","sequence_number":1,"item_id":"msg-1","output_index":0,"content_index":0,"delta":"{\"ok\":true}"}

            data: {"type":"response.completed","sequence_number":2,"response":{"id":"resp-json","model":"qwen4-35b-a3b","created_at":1,"status":"completed"}}

            data: [DONE]

            """;

        foreach (var useQwen3Next in new[] { false, true })
        {
            string? requestJson = null;
            var handler = new CaptureHttpMessageHandler(async request =>
            {
                requestJson = request.Content is null ? null : await request.Content.ReadAsStringAsync();
                return stream
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(streamPayload, Encoding.UTF8, "text/event-stream") }
                    : JsonResponse(nonStreamPayload);
            });

            using var httpClient = new HttpClient(handler);
            using IChatClient client = useQwen3Next
                ? new VllmQwen3NextChatClient("https://dashscope.aliyuncs.com/compatible-mode/v1", "test-key", "qwen4-35b-a3b", httpClient, VllmApiMode.Responses)
                : new TestVllmChatClient("http://localhost:8000/{0}/{1}", httpClient, VllmApiMode.Responses);

            var options = new ChatOptions { ResponseFormat = ChatResponseFormat.Json };
            if (stream)
            {
                await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], options))
                {
                }
            }
            else
            {
                await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], options);
            }

            Assert.NotNull(requestJson);
            using var doc = JsonDocument.Parse(requestJson!);
            var root = doc.RootElement;
            Assert.False(root.TryGetProperty("response_format", out _));
            Assert.False(root.TryGetProperty("structured_outputs", out _));
            Assert.Equal("json_object", root.GetProperty("text").GetProperty("format").GetProperty("type").GetString());
        }
    }

    [Fact]
    public async Task Qwen3Next_ResponsesMode_JsonSchema_ShouldFlattenIntoTextFormatAndOmitResponseFormat()
    {
        string? requestJson = null;
        var handler = new CaptureHttpMessageHandler(async request =>
        {
            requestJson = request.Content is null ? null : await request.Content.ReadAsStringAsync();
            return JsonResponse("""
                {"id":"resp-schema","object":"response","created_at":1,"status":"completed","model":"qwen4-35b-a3b","output":[{"id":"msg-1","type":"message","role":"assistant","content":[{"type":"output_text","text":"{\"name\":\"a\"}"}]}]}
                """);
        });

        using var schemaDoc = JsonDocument.Parse("""{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}""");
        using var httpClient = new HttpClient(handler);
        using var client = new VllmQwen3NextChatClient(
            "https://dashscope.aliyuncs.com/compatible-mode/v1",
            "test-key",
            "qwen4-35b-a3b",
            httpClient,
            VllmApiMode.Responses);

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions { ResponseFormat = ChatResponseFormat.ForJsonSchema(schemaDoc.RootElement, "person", "desc") });

        Assert.NotNull(requestJson);
        using var doc = JsonDocument.Parse(requestJson!);
        var root = doc.RootElement;
        Assert.False(root.TryGetProperty("response_format", out _));
        Assert.False(root.TryGetProperty("structured_outputs", out _));
        var fmt = root.GetProperty("text").GetProperty("format");
        Assert.Equal("json_schema", fmt.GetProperty("type").GetString());
        Assert.Equal("person", fmt.GetProperty("name").GetString());
        Assert.Equal("desc", fmt.GetProperty("description").GetString());
        Assert.True(fmt.GetProperty("strict").GetBoolean());
        Assert.Equal("object", fmt.GetProperty("schema").GetProperty("type").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BaseAndQwenClients_ResponsesMode_JsonObject_ShouldSendTextFormatWithoutResponseFormat(bool stream)
    {
        var requests = new List<string>();
        var handler = new CaptureHttpMessageHandler(async request =>
        {
            requests.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync());
            return stream
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """
                        data: {"type":"response.created","sequence_number":0,"response":{"id":"resp-json","model":"qwen4-35b-a3b","created_at":1}}

                        data: {"type":"response.output_text.delta","sequence_number":1,"item_id":"msg-1","output_index":0,"content_index":0,"delta":"{\"ok\":true}"}

                        data: {"type":"response.completed","sequence_number":2,"response":{"id":"resp-json","model":"qwen4-35b-a3b","created_at":1,"status":"completed","usage":{"input_tokens":1,"output_tokens":2,"total_tokens":3}}}

                        data: [DONE]

                        """,
                        Encoding.UTF8,
                        "text/event-stream")
                }
                : JsonResponse("""{"id":"resp-json","object":"response","created_at":1,"status":"completed","model":"qwen4-35b-a3b","output":[{"id":"msg-1","type":"message","role":"assistant","content":[{"type":"output_text","text":"{\"ok\":true}"}]}]}""");
        });

        using var httpClient = new HttpClient(handler);
        using var baseClient = new TestVllmChatClient("http://localhost:8000/v1", httpClient, VllmApiMode.Responses);
        using var qwenClient = new VllmQwen3NextChatClient("http://localhost:8000/v1", "test-key", "qwen4-35b-a3b", httpClient, VllmApiMode.Responses);

        var options = new ChatOptions { ResponseFormat = ChatResponseFormat.Json };
        foreach (var client in new IChatClient[] { baseClient, qwenClient })
        {
            if (stream)
            {
                await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], options))
                {
                }
            }
            else
            {
                await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], options);
            }
        }

        Assert.Equal(2, requests.Count);
        foreach (var requestJson in requests)
        {
            using var doc = JsonDocument.Parse(requestJson);
            var root = doc.RootElement;
            Assert.False(root.TryGetProperty("response_format", out _));
            Assert.False(root.TryGetProperty("structured_outputs", out _));
            Assert.Equal("json_object", root.GetProperty("text").GetProperty("format").GetProperty("type").GetString());
        }
    }

    [Fact]
    public async Task BaseAndQwenClients_ResponsesMode_JsonSchema_ShouldSendFlattenedTextFormatWithoutResponseFormat()
    {
        var requests = new List<string>();
        var handler = new CaptureHttpMessageHandler(async request =>
        {
            requests.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync());
            return JsonResponse("""{"id":"resp-schema","object":"response","created_at":1,"status":"completed","model":"qwen4-35b-a3b","output":[{"id":"msg-1","type":"message","role":"assistant","content":[{"type":"output_text","text":"{\"name\":\"Alice\"}"}]}]}""");
        });

        using var httpClient = new HttpClient(handler);
        using var baseClient = new TestVllmChatClient("http://localhost:8000/v1", httpClient, VllmApiMode.Responses);
        using var qwenClient = new VllmQwen3NextChatClient("http://localhost:8000/v1", "test-key", "qwen4-35b-a3b", httpClient, VllmApiMode.Responses);

        using var schemaDoc = JsonDocument.Parse("""{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}""");
        var options = new ChatOptions
        {
            ResponseFormat = ChatResponseFormat.ForJsonSchema(schemaDoc.RootElement, "person", "A single person payload")
        };

        await baseClient.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], options);
        await qwenClient.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], options);

        Assert.Equal(2, requests.Count);
        foreach (var requestJson in requests)
        {
            using var doc = JsonDocument.Parse(requestJson);
            var root = doc.RootElement;
            Assert.False(root.TryGetProperty("response_format", out _));
            Assert.False(root.TryGetProperty("structured_outputs", out _));
            var format = root.GetProperty("text").GetProperty("format");
            Assert.Equal("json_schema", format.GetProperty("type").GetString());
            Assert.Equal("person", format.GetProperty("name").GetString());
            Assert.Equal("A single person payload", format.GetProperty("description").GetString());
            Assert.True(format.GetProperty("strict").GetBoolean());
            Assert.Equal("object", format.GetProperty("schema").GetProperty("type").GetString());
        }
    }

    [Fact]
    public async Task BaseClient_ResponsesModeStreaming_ShouldParseReasoningTextDeltaWithoutDoneMarker()
    {
        var handler = new CaptureHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """
                event: response.created
                data: {"type":"response.created","sequence_number":0,"response":{"id":"resp-r","model":"Qwen-local","created_at":1,"status":"in_progress"}}

                event: response.reasoning_text.delta
                data: {"type":"response.reasoning_text.delta","sequence_number":1,"item_id":"rs-1","output_index":0,"content_index":0,"delta":"Think "}

                event: response.reasoning_text.delta
                data: {"type":"response.reasoning_text.delta","sequence_number":2,"item_id":"rs-1","output_index":0,"content_index":0,"delta":"first."}

                event: response.output_text.delta
                data: {"type":"response.output_text.delta","sequence_number":3,"item_id":"msg-1","output_index":1,"content_index":0,"delta":"2"}

                event: response.completed
                data: {"type":"response.completed","sequence_number":4,"response":{"id":"resp-r","model":"Qwen-local","created_at":1,"status":"completed","usage":{"input_tokens":10,"output_tokens":5,"total_tokens":15}}}

                """,
                Encoding.UTF8,
                "text/event-stream")
        }));

        using var httpClient = new HttpClient(handler);
        using var client = new TestVllmChatClient("http://localhost:8000/v1", httpClient, VllmApiMode.Responses);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "1+1?")]))
        {
            updates.Add(update);
        }

        var reasoning = string.Concat(updates.OfType<ReasoningChatResponseUpdate>().Where(u => u.Thinking).Select(u => u.Text));
        var answer = string.Concat(updates.OfType<ReasoningChatResponseUpdate>().Where(u => !u.Thinking).Select(u => u.Text));
        var usage = Assert.Single(updates.OfType<UsageChatResponseUpdate>()).Usage;
        var finish = Assert.Single(updates, u => u.FinishReason.HasValue).FinishReason;

        Assert.Equal("Think first.", reasoning);
        Assert.Equal("2", answer);
        Assert.Equal(15, usage?.TotalTokenCount);
        Assert.Equal(ChatFinishReason.Stop, finish);
    }

    [Fact]
    public async Task BaseClient_ResponsesModeNonStreaming_ShouldReadReasoningContentWhenSummaryEmptyAndAvoidDuplicatingSummary()
    {
        var handler = new CaptureHttpMessageHandler(_ => Task.FromResult(JsonResponse("""
            {
              "id": "resp-rs-1",
              "object": "response",
              "created_at": 1,
              "status": "completed",
              "model": "Qwen-local",
              "output": [
                {
                  "id": "rs-1",
                  "type": "reasoning",
                  "summary": [],
                  "content": [{ "type": "reasoning_text", "text": "Reasoning from content" }]
                },
                {
                  "id": "msg-1",
                  "type": "message",
                  "role": "assistant",
                  "content": [{ "type": "output_text", "text": "2" }]
                }
              ]
            }
            """)));

        using var httpClient = new HttpClient(handler);
        using var client = new TestVllmChatClient("http://localhost:8000/v1", httpClient, VllmApiMode.Responses);

        var response = Assert.IsType<ReasoningChatResponse>(await client.GetResponseAsync([new ChatMessage(ChatRole.User, "1+1?")]));
        Assert.Equal("Reasoning from content", response.Reason);
        Assert.Equal("2", response.Text);

        var summaryHandler = new CaptureHttpMessageHandler(_ => Task.FromResult(JsonResponse("""
            {
              "id": "resp-rs-2",
              "object": "response",
              "created_at": 1,
              "status": "completed",
              "model": "Qwen-local",
              "output": [
                {
                  "id": "rs-2",
                  "type": "reasoning",
                  "summary": [{ "type": "summary_text", "text": "Summary wins" }],
                  "content": [{ "type": "reasoning_text", "text": "Duplicate content" }]
                },
                {
                  "id": "msg-2",
                  "type": "message",
                  "role": "assistant",
                  "content": [{ "type": "output_text", "text": "ok" }]
                }
              ]
            }
            """)));

        using var summaryHttpClient = new HttpClient(summaryHandler);
        using var summaryClient = new TestVllmChatClient("http://localhost:8000/v1", summaryHttpClient, VllmApiMode.Responses);

        var summaryResponse = Assert.IsType<ReasoningChatResponse>(await summaryClient.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));
        Assert.Equal("Summary wins", summaryResponse.Reason);
    }

    [Fact]
    public async Task BaseClient_ResponsesModeStreaming_ShouldHandleIncompleteAndRejectLateContent()
    {
        const string incompletePayload = """
            event: response.reasoning_text.delta
            data: {"type":"response.reasoning_text.delta","sequence_number":0,"item_id":"rs-1","output_index":0,"content_index":0,"delta":"partial"}

            event: response.incomplete
            data: {"type":"response.incomplete","sequence_number":1,"response":{"id":"resp-inc","model":"Qwen-local","created_at":1,"status":"incomplete","usage":{"input_tokens":12,"output_tokens":25,"total_tokens":37}}}

            """;

        var handler = new CaptureHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(incompletePayload, Encoding.UTF8, "text/event-stream")
        }));

        using var httpClient = new HttpClient(handler);
        using var client = new TestVllmChatClient("http://localhost:8000/v1", httpClient, VllmApiMode.Responses);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "long")]))
        {
            updates.Add(update);
        }

        Assert.Equal("partial", string.Concat(updates.OfType<ReasoningChatResponseUpdate>().Where(u => u.Thinking).Select(u => u.Text)));
        var usageUpdate = Assert.Single(updates.OfType<UsageChatResponseUpdate>());
        Assert.Equal(37, usageUpdate.Usage?.TotalTokenCount);
        var finishIndex = updates.FindIndex(u => u.FinishReason.HasValue);
        Assert.True(updates.IndexOf(usageUpdate) < finishIndex);
        Assert.Equal(ChatFinishReason.Length, updates[finishIndex].FinishReason);

        var latePayload = incompletePayload + "data: {\"type\":\"response.reasoning_text.delta\",\"delta\":\"late\"}\n\n";
        var lateHandler = new CaptureHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(latePayload, Encoding.UTF8, "text/event-stream")
        }));
        using var lateHttpClient = new HttpClient(lateHandler);
        using var lateClient = new TestVllmChatClient("http://localhost:8000/v1", lateHttpClient, VllmApiMode.Responses);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in lateClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "long")]))
            {
            }
        });
        Assert.Equal("Responses emitted content after completion.", ex.Message);
    }

    [Fact]
    public async Task BaseClient_ResponsesModeStreaming_ShouldThrowOnFailedEvent()
    {
        const string failedPayload = """
            event: response.failed
            data: {"type":"response.failed","sequence_number":0,"response":{"id":"resp-fail","status":"failed","error":{"code":"server_error","message":"boom on server"}}}

            """;

        var handler = new CaptureHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(failedPayload, Encoding.UTF8, "text/event-stream")
        }));

        using var httpClient = new HttpClient(handler);
        using var client = new TestVllmChatClient("http://localhost:8000/v1", httpClient, VllmApiMode.Responses);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
            {
            }
        });
        Assert.Contains("boom on server", ex.Message);
    }

    [Fact]
    public async Task BaseClient_ResponsesModeStreaming_ShouldSkipSseIdRetryAndCommentLines()
    {
        const string bailianSse = """
            id:1
            retry:3000
            event:response.created
            :HTTP_STATUS/200
            data:{"sequence_number":0,"type":"response.created","response":{"id":"resp-bailian","model":"qwen4-35b-a3b","created_at":1,"status":"queued"}}

            id:2
            event:response.reasoning_text.delta
            :HTTP_STATUS/200
            data:{"delta":"Think","sequence_number":1,"output_index":0,"type":"response.reasoning_text.delta","content_index":0,"item_id":"rs_1"}

            id:3
            event:response.output_text.delta
            :HTTP_STATUS/200
            data:{"delta":"2","sequence_number":2,"output_index":1,"type":"response.output_text.delta","content_index":0,"item_id":"msg_1"}

            id:4
            event:response.completed
            :HTTP_STATUS/200
            data:{"sequence_number":3,"type":"response.completed","response":{"id":"resp-bailian","model":"qwen4-35b-a3b","created_at":1,"status":"completed","usage":{"input_tokens":10,"output_tokens":5,"total_tokens":15}}}

            """;

        var handler = new CaptureHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(bailianSse, Encoding.UTF8, "text/event-stream")
        }));

        using var httpClient = new HttpClient(handler);
        using var client = new TestVllmChatClient("http://localhost:8000/v1", httpClient, VllmApiMode.Responses);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "1+1?")]))
        {
            updates.Add(update);
        }

        var reasoning = string.Concat(updates.OfType<ReasoningChatResponseUpdate>().Where(u => u.Thinking).Select(u => u.Text));
        var answer = string.Concat(updates.OfType<ReasoningChatResponseUpdate>().Where(u => !u.Thinking).Select(u => u.Text));
        var usage = Assert.Single(updates.OfType<UsageChatResponseUpdate>()).Usage;
        var finish = Assert.Single(updates, u => u.FinishReason.HasValue).FinishReason;

        Assert.Equal("Think", reasoning);
        Assert.Equal("2", answer);
        Assert.Equal(15, usage?.TotalTokenCount);
        Assert.Equal(ChatFinishReason.Stop, finish);
    }

    private static HttpResponseMessage JsonResponse(string json)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private sealed class TestVllmChatClient : VllmBaseChatClient
    {
        public TestVllmChatClient(string endpoint, HttpClient httpClient, VllmApiMode apiMode)
            : base(endpoint, token: null, modelId: "test-model", httpClient, apiMode)
        {
        }
    }

    private sealed class CaptureHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request);
    }
}
