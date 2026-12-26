using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.Extensions.AI;

internal sealed class VllmResponsesResponse
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("object")]
    public string? Object { get; set; }

    [JsonPropertyName("created_at")]
    public long CreatedAt { get; set; }

    [JsonPropertyName("model")]
    public string? Model { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("output")]
    public VllmResponsesOutputItem[]? Output { get; set; }

    [JsonPropertyName("output_text")]
    public string? OutputText { get; set; }

    [JsonPropertyName("usage")]
    public VllmResponsesUsage? Usage { get; set; }

    [JsonPropertyName("error")]
    public VllmResponsesError? Error { get; set; }
}

internal sealed class VllmResponsesOutputItem
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("role")]
    public string? Role { get; set; }

    [JsonPropertyName("content")]
    public VllmResponsesContentPart[]? Content { get; set; }

    [JsonPropertyName("summary")]
    public VllmResponsesContentPart[]? Summary { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("arguments")]
    public string? Arguments { get; set; }

    [JsonPropertyName("call_id")]
    public string? CallId { get; set; }
}

internal sealed class VllmResponsesContentPart
{
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("text")]
    public string? Text { get; set; }
}

/// <summary>Responses usage; counters are raw JSON so "absent" and explicit zero stay distinguishable and invalid values are rejected by the shared accumulator.</summary>
internal sealed class VllmResponsesUsage
{
    [JsonPropertyName("input_tokens")]
    public JsonElement? InputTokens { get; set; }

    [JsonPropertyName("output_tokens")]
    public JsonElement? OutputTokens { get; set; }

    [JsonPropertyName("total_tokens")]
    public JsonElement? TotalTokens { get; set; }

    [JsonPropertyName("input_tokens_details")]
    public VllmInputTokensDetails? InputTokensDetails { get; set; }
}

internal sealed class VllmInputTokensDetails
{
    [JsonPropertyName("cached_tokens")]
    public JsonElement? CachedTokens { get; set; }
}

internal sealed class VllmResponsesError
{
    [JsonPropertyName("code")]
    public string? Code { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("param")]
    public string? Param { get; set; }
}
