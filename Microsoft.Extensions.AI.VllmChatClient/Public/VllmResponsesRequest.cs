using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.Extensions.AI;

internal sealed class VllmResponsesRequest
{
    public required string Model { get; set; }
    public required object[] Input { get; set; }
    public bool Stream { get; set; }
    public IEnumerable<VllmResponsesFunctionTool>? Tools { get; set; }
    [JsonPropertyName("tool_choice")]
    public object? ToolChoice { get; set; }
    [JsonPropertyName("response_format")]
    public JsonElement? ResponseFormat { get; set; }
    /// <summary>Responses API structured output setting (<c>text.format</c>), mapped from <see cref="ChatOptions.ResponseFormat"/> by <see cref="VllmBaseChatClient"/>.</summary>
    public VllmResponsesTextOptions? Text { get; set; }
    public VllmReasoningOptions? Reasoning { get; set; }
    public bool? EnableThinking { get; set; }
    public bool? PreserveThinking { get; set; }
    public Dictionary<string, object?>? ChatTemplateKwargs { get; set; }
    public float? Temperature { get; set; }
    [JsonPropertyName("top_p")]
    public float? TopP { get; set; }
    [JsonPropertyName("max_output_tokens")]
    public int? MaxOutputTokens { get; set; }
    [JsonPropertyName("stream_options")]
    public VllmStreamOptions? StreamOptions { get; set; }
    [JsonExtensionData]
    public Dictionary<string, object?>? ExtraBody { get; set; }
}

internal sealed class VllmResponsesTextOptions
{
    public required VllmResponsesTextFormat Format { get; set; }
}

/// <summary>
/// The Responses wire shape: exactly <c>{"type":"json_object"}</c> for JSON Object mode; for JSON Schema mode
/// <c>{"type":"json_schema","name":...,"schema":...,"strict":...}</c> (the members are omitted when null).
/// </summary>
internal sealed class VllmResponsesTextFormat
{
    public required string Type { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public JsonElement? Schema { get; set; }
    public bool? Strict { get; set; }
}

internal sealed class VllmResponsesFunctionTool
{
    public string Type { get; set; } = "function";
    public required string Name { get; set; }
    public required string Description { get; set; }
    public required VllmFunctionToolParameters Parameters { get; set; }
    public bool? Strict { get; set; }
}

internal sealed class VllmResponsesFunctionToolChoice
{
    public string Type { get; set; } = "function";
    public required string Name { get; set; }
}

internal sealed class VllmResponsesMessageInput
{
    public required string Role { get; set; }
    public object? Content { get; set; }
}

internal sealed class VllmResponsesFunctionCallInput
{
    public string Type { get; set; } = "function_call";
    public required string Name { get; set; }
    public required string Arguments { get; set; }
    [JsonPropertyName("call_id")]
    public required string CallId { get; set; }
}

internal sealed class VllmResponsesFunctionCallOutputInput
{
    public string Type { get; set; } = "function_call_output";
    [JsonPropertyName("call_id")]
    public required string CallId { get; set; }
    public required string Output { get; set; }
}

internal sealed class VllmResponsesImageContentPart
{
    public string Type { get; set; } = "input_image";
    [JsonPropertyName("image_url")]
    public required string ImageUrl { get; set; }
    public string Detail { get; set; } = "auto";
}

internal sealed class VllmResponsesTextContentPart
{
    public string Type { get; set; } = "input_text";
    public required string Text { get; set; }
}
