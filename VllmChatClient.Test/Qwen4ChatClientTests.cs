using Microsoft.Extensions.AI;
using System.Net;
using System.Text;
using System.Text.Json;

namespace VllmChatClient.Test;

public class Qwen4ChatClientTests
{
    [Theory]
    [InlineData("依据 [", "1]", "后续条款", "依据 [1]")]
    [InlineData("依据", " [12][3]", "后续条款", "依据 [12][3]")]
    [InlineData("[", "链接](url)", "后续条款", "[链接](url)")]
    [InlineData("依据 [ ", " 2 ]", "后续条款", "依据 [  2 ]")]
    public async Task StreamingWithTools_ReleasesCitationBeforeNextParagraph(
        string first, string second, string next, string prefix)
    {
        var updates = await StreamWithTools(first, second, next);
        var text = updates.Select(u => u.Text).Where(t => !string.IsNullOrEmpty(t)).ToArray();
        Assert.Equal(prefix + next, string.Concat(text));
        Assert.Equal(next, text.Last());
        Assert.Empty(updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>());
    }

    [Fact]
    public async Task StreamingWithTools_SplitArrayStillBecomesOneToolCall()
    {
        var updates = await StreamWithTools("[", " ", """{"name":"search","arguments":{"query":"[1]"}}""", "]");
        var call = Assert.Single(updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>());
        Assert.Equal("search", call.Name);
        Assert.Equal("[1]", call.Arguments!["query"]?.ToString());
        Assert.Empty(string.Concat(updates.Select(u => u.Text)));
    }

    private static async Task<List<ChatResponseUpdate>> StreamWithTools(params string[] pieces)
    {
        var sse = string.Concat(pieces.Select(content => "data: " + JsonSerializer.Serialize(
            new { choices = new[] { new { delta = new { content }, index = 0 } } }) + "\n\n")) + "data: [DONE]\n\n";
        using var http = new HttpClient(new CaptureHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
        })));
        using var client = new VllmQwen4ChatClient("https://example.test/v1", "test", "Qwen-local", http);
        var options = new ChatOptions { Tools = [AIFunctionFactory.Create((string query) => query, "search")] };
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "查询")], options))
            updates.Add(update);
        return updates;
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Qwen4AndQwen3Next_ResponsesMode_StructuredOutput_ShouldSendTextFormatWithoutStructuredOutputs(
        bool useQwen4Client,
        bool useJsonSchema)
    {
        string? requestJson = null;
        var handler = new CaptureHttpMessageHandler(async request =>
        {
            requestJson = request.Content is null ? null : await request.Content.ReadAsStringAsync();
            return JsonResponse("""
                {"id":"resp-qwen4","object":"response","created_at":1,"status":"completed","model":"Qwen-local","output":[{"id":"msg-1","type":"message","role":"assistant","content":[{"type":"output_text","text":"{\"answer\":2}"}]}]}
                """);
        });

        using var httpClient = new HttpClient(handler);
        using IChatClient client = useQwen4Client
            ? new VllmQwen4ChatClient("http://localhost:8001/v1", "test-key", "Qwen-local", httpClient, VllmApiMode.Responses)
            : new VllmQwen3NextChatClient("http://localhost:8001/v1", "test-key", "qwen4-35b-a3b", httpClient, VllmApiMode.Responses);

        using var schemaDoc = JsonDocument.Parse("""{"type":"object","properties":{"answer":{"type":"integer"}},"required":["answer"]}""");
        var options = new ChatOptions
        {
            ResponseFormat = useJsonSchema
                ? ChatResponseFormat.ForJsonSchema(schemaDoc.RootElement, "ans", "answer")
                : ChatResponseFormat.Json
        };

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "1+1?")], options);

        Assert.NotNull(requestJson);
        using var doc = JsonDocument.Parse(requestJson!);
        var root = doc.RootElement;
        Assert.False(root.TryGetProperty("response_format", out _));
        Assert.False(root.TryGetProperty("structured_outputs", out _));
        Assert.Equal(
            useJsonSchema ? "json_schema" : "json_object",
            root.GetProperty("text").GetProperty("format").GetProperty("type").GetString());
    }

    [Fact]
    public async Task Qwen4Client_ResponsesMode_ThinkingDisabled_ShouldSendChatTemplateKwargs()
    {
        string? requestJson = null;
        var handler = new CaptureHttpMessageHandler(async request =>
        {
            requestJson = request.Content is null ? null : await request.Content.ReadAsStringAsync();
            return JsonResponse("""
                {"id":"resp-no-think","object":"response","created_at":1,"status":"completed","model":"Qwen-local","output":[{"id":"msg-1","type":"message","role":"assistant","content":[{"type":"output_text","text":"2"}]}]}
                """);
        });

        using var httpClient = new HttpClient(handler);
        using var client = new VllmQwen4ChatClient("http://localhost:8001/v1", "test-key", "Qwen-local", httpClient, VllmApiMode.Responses);

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "1+1?")],
            new VllmChatOptions { ThinkingEnabled = false });

        using var doc = JsonDocument.Parse(requestJson!);
        var root = doc.RootElement;
        Assert.False(root.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
        Assert.False(root.TryGetProperty("reasoning", out _));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("low")]
    [InlineData("high")]
    [InlineData("xhigh")]
    [InlineData("LOW")]
    public async Task Qwen4Client_ResponsesMode_ThinkingEnabledWithEffort_ShouldSendKwargsAndReasoningEffort(string effort)
    {
        string? requestJson = null;
        var handler = new CaptureHttpMessageHandler(async request =>
        {
            requestJson = request.Content is null ? null : await request.Content.ReadAsStringAsync();
            return JsonResponse("""
                {"id":"resp-think","object":"response","created_at":1,"status":"completed","model":"Qwen-local","output":[{"id":"msg-1","type":"message","role":"assistant","content":[{"type":"output_text","text":"2"}]}]}
                """);
        });

        using var httpClient = new HttpClient(handler);
        using var client = new VllmQwen4ChatClient("http://localhost:8001/v1", "test-key", "Qwen-local", httpClient, VllmApiMode.Responses);

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "1+1?")],
            new VllmChatOptions
            {
                ThinkingEnabled = true,
                PreserveThinking = true,
                ReasoningEffort = effort,
            });

        using var doc = JsonDocument.Parse(requestJson!);
        var root = doc.RootElement;
        var kwargs = root.GetProperty("chat_template_kwargs");
        Assert.True(kwargs.GetProperty("enable_thinking").GetBoolean());
        Assert.True(kwargs.GetProperty("preserve_thinking").GetBoolean());
        Assert.Equal(effort.Trim().ToLowerInvariant(), root.GetProperty("reasoning").GetProperty("effort").GetString());
    }

    [Fact]
    public async Task Qwen4Client_ChatCompletionsMode_ShouldSendChatTemplateKwargsAndTopLevelReasoningEffort()
    {
        string? requestJson = null;
        var handler = new CaptureHttpMessageHandler(async request =>
        {
            requestJson = request.Content is null ? null : await request.Content.ReadAsStringAsync();
            return JsonResponse("""
                {"id":"chatcmpl-1","object":"chat.completion","created":1,"model":"Qwen-local","choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"2"}}]}
                """);
        });

        using var httpClient = new HttpClient(handler);
        using var client = new VllmQwen4ChatClient("http://localhost:8001/v1", "test-key", "Qwen-local", httpClient, VllmApiMode.ChatCompletions);

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "1+1?")],
            new VllmChatOptions
            {
                ThinkingEnabled = true,
                PreserveThinking = false,
                ReasoningEffort = "high",
            });

        using var doc = JsonDocument.Parse(requestJson!);
        var root = doc.RootElement;
        var kwargs = root.GetProperty("chat_template_kwargs");
        Assert.True(kwargs.GetProperty("enable_thinking").GetBoolean());
        Assert.False(kwargs.GetProperty("preserve_thinking").GetBoolean());
        Assert.Equal("high", root.GetProperty("reasoning_effort").GetString());
    }

    [Theory]
    [InlineData("medium")]
    [InlineData("off")]
    [InlineData("max")]
    public async Task Qwen4Client_InvalidReasoningEffort_ShouldThrowBeforeSendingRequest(string effort)
    {
        var called = false;
        var handler = new CaptureHttpMessageHandler(_ =>
        {
            called = true;
            return Task.FromResult(JsonResponse("{}"));
        });

        using var httpClient = new HttpClient(handler);
        using var client = new VllmQwen4ChatClient("http://localhost:8001/v1", "test-key", "Qwen-local", httpClient, VllmApiMode.Responses);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "1+1?")],
            new VllmChatOptions { ReasoningEffort = effort }));

        Assert.False(called);
        Assert.Contains("none, low, high, xhigh", ex.Message);
    }

    [Fact]
    public async Task Qwen4Client_ResponsesMode_ShouldAllowImageAndVideoInputs()
    {
        string? requestJson = null;
        var handler = new CaptureHttpMessageHandler(async request =>
        {
            requestJson = request.Content is null ? null : await request.Content.ReadAsStringAsync();
            return JsonResponse("""
                {"id":"resp-mm","object":"response","created_at":1,"status":"completed","model":"Qwen-local","output":[{"id":"msg-1","type":"message","role":"assistant","content":[{"type":"output_text","text":"red"}]}]}
                """);
        });

        using var httpClient = new HttpClient(handler);
        using var client = new VllmQwen4ChatClient("http://localhost:8001/v1", "test-key", "Qwen-local", httpClient, VllmApiMode.Responses);

        var message = new ChatMessage(
            ChatRole.User,
            [
                new DataContent(new byte[] { 1, 2, 3 }, "image/png"),
                new DataContent(new byte[] { 4, 5, 6 }, "video/mp4"),
                new TextContent("Describe"),
            ]);

        var response = await client.GetResponseAsync([message]);
        Assert.Equal("red", response.Text);

        using var doc = JsonDocument.Parse(requestJson!);
        var content = doc.RootElement.GetProperty("input")[0].GetProperty("content");
        Assert.Contains(content.EnumerateArray(), p => p.GetProperty("type").GetString() == "input_image");
        Assert.Contains(content.EnumerateArray(), p => p.GetProperty("type").GetString() == "input_text");
    }

    [Fact]
    public async Task Qwen4Client_ResponsesStreaming_ReasoningTextAndParallelToolCalls_ShouldEmitAllUpdates()
    {
        const string sse = """
            event: response.created
            data: {"type":"response.created","sequence_number":0,"response":{"id":"resp-tc","model":"Qwen-local","created_at":1,"status":"in_progress"}}

            event: response.reasoning_text.delta
            data: {"type":"response.reasoning_text.delta","sequence_number":1,"item_id":"rs-1","output_index":0,"content_index":0,"delta":"Calling both cities."}

            event: response.output_item.added
            data: {"type":"response.output_item.added","sequence_number":2,"output_index":1,"item":{"id":"fc-1","type":"function_call","call_id":"call-bj","name":"get_weather","arguments":""}}

            event: response.function_call_arguments.delta
            data: {"type":"response.function_call_arguments.delta","sequence_number":3,"item_id":"fc-1","output_index":1,"delta":"{\"city\":\"Beijing\"}"}

            event: response.output_item.done
            data: {"type":"response.output_item.done","sequence_number":4,"output_index":1,"item":{"id":"fc-1","type":"function_call","call_id":"call-bj","name":"get_weather","arguments":"{\"city\":\"Beijing\"}"}}

            event: response.output_item.added
            data: {"type":"response.output_item.added","sequence_number":5,"output_index":2,"item":{"id":"fc-2","type":"function_call","call_id":"call-sh","name":"get_weather","arguments":""}}

            event: response.function_call_arguments.delta
            data: {"type":"response.function_call_arguments.delta","sequence_number":6,"item_id":"fc-2","output_index":2,"delta":"{\"city\":\"Shanghai\"}"}

            event: response.output_item.done
            data: {"type":"response.output_item.done","sequence_number":7,"output_index":2,"item":{"id":"fc-2","type":"function_call","call_id":"call-sh","name":"get_weather","arguments":"{\"city\":\"Shanghai\"}"}}

            event: response.completed
            data: {"type":"response.completed","sequence_number":8,"response":{"id":"resp-tc","model":"Qwen-local","created_at":1,"status":"completed","usage":{"input_tokens":20,"output_tokens":15,"total_tokens":35}}}

            """;

        var handler = new CaptureHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
        }));

        using var httpClient = new HttpClient(handler);
        using var client = new VllmQwen4ChatClient("http://localhost:8001/v1", "test-key", "Qwen-local", httpClient, VllmApiMode.Responses);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Weather in BJ and SH")]))
        {
            updates.Add(update);
        }

        var reasoning = string.Concat(updates.OfType<ReasoningChatResponseUpdate>().Where(u => u.Thinking).Select(u => u.Text));
        var calls = updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>().ToArray();
        var usage = Assert.Single(updates.OfType<UsageChatResponseUpdate>()).Usage;
        var finish = Assert.Single(updates, u => u.FinishReason.HasValue).FinishReason;

        Assert.Equal("Calling both cities.", reasoning);
        Assert.Equal(new[] { "call-bj", "call-sh" }, calls.Select(c => c.CallId));
        Assert.All(calls, c => Assert.Equal("Calling both cities.", c.AdditionalProperties?["reasoning_content"]));
        Assert.Equal(35, usage?.TotalTokenCount);
        Assert.Equal(ChatFinishReason.ToolCalls, finish);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Qwen3NextAndQwen4_AliyunChatCompletions_StructuredOutput_OmitsFormatAndStructuredOutputs(
        bool useQwen4Client,
        bool useJsonSchema)
    {
        string? requestJson = null;
        var handler = new CaptureHttpMessageHandler(async request =>
        {
            requestJson = request.Content is null ? null : await request.Content.ReadAsStringAsync();
            return JsonResponse("""
                {"id":"chatcmpl-aliyun","object":"chat.completion","created":1,"model":"qwen4-35b-a3b","choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"{\"answer\":2}"}}]}
                """);
        });

        using var httpClient = new HttpClient(handler);
        using IChatClient client = useQwen4Client
            ? new VllmQwen4ChatClient("https://dashscope.aliyuncs.com/compatible-mode/v1", "test-key", "qwen4-35b-a3b", httpClient, VllmApiMode.ChatCompletions)
            : new VllmQwen3NextChatClient("https://dashscope.aliyuncs.com/compatible-mode/v1", "test-key", "qwen4-35b-a3b", httpClient, VllmApiMode.ChatCompletions);

        using var schemaDoc = JsonDocument.Parse("""{"type":"object","properties":{"answer":{"type":"integer"}},"required":["answer"]}""");
        var options = new ChatOptions
        {
            ResponseFormat = useJsonSchema
                ? ChatResponseFormat.ForJsonSchema(schemaDoc.RootElement, "ans", "answer")
                : ChatResponseFormat.Json
        };

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "1+1?")], options);

        Assert.NotNull(requestJson);
        using var doc = JsonDocument.Parse(requestJson!);
        var root = doc.RootElement;
        Assert.Equal(
            useJsonSchema ? "json_schema" : "json_object",
            root.GetProperty("response_format").GetProperty("type").GetString());
        Assert.False(root.TryGetProperty("format", out _));
        Assert.False(root.TryGetProperty("extra_body", out var extra) && extra.TryGetProperty("structured_outputs", out _));
    }

    [Theory]
    [InlineData("qwen3.8-max")]
    [InlineData("qwen3.8-27b")]
    public async Task Qwen38_ThinkingDisabled_IgnoresUnsupportedReasoningEffort(string modelId)
    {
        string? requestJson = null;
        var handler = new CaptureHttpMessageHandler(async request =>
        {
            requestJson = request.Content is null ? null : await request.Content.ReadAsStringAsync();
            return JsonResponse("""
                {"id":"chatcmpl-qwen38","object":"chat.completion","created":1,"model":"qwen3.8-max","choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"ok"}}]}
                """);
        });

        using var httpClient = new HttpClient(handler);
        using var client = new VllmQwen3NextChatClient(
            "https://dashscope.aliyuncs.com/compatible-mode/v1",
            "test-key",
            modelId,
            httpClient,
            VllmApiMode.ChatCompletions);

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            new VllmChatOptions { ThinkingEnabled = false, ReasoningEffort = "none" });

        Assert.NotNull(requestJson);
        using var doc = JsonDocument.Parse(requestJson!);
        var root = doc.RootElement;
        Assert.False(root.GetProperty("enable_thinking").GetBoolean());
        Assert.False(root.TryGetProperty("reasoning_effort", out _));
    }

    [Fact]
    public async Task Qwen38_ThinkingEnabled_InvalidReasoningEffort_StillThrows()
    {
        var called = false;
        var handler = new CaptureHttpMessageHandler(_ =>
        {
            called = true;
            return Task.FromResult(JsonResponse("{}"));
        });

        using var httpClient = new HttpClient(handler);
        using var client = new VllmQwen3NextChatClient(
            "https://dashscope.aliyuncs.com/compatible-mode/v1",
            "test-key",
            "qwen3.8-27b",
            httpClient,
            VllmApiMode.ChatCompletions);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            new VllmChatOptions { ThinkingEnabled = true, ReasoningEffort = "none" }));

        Assert.False(called);
        Assert.Contains("low, medium, xhigh", ex.Message);
    }

    private static HttpResponseMessage JsonResponse(string json)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class CaptureHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request);
    }
}
