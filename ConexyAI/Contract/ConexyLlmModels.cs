using System.Text.Json;
using System.Text.Json.Serialization;

namespace ConexyAI.Contract;

/// <summary>
/// A chat message whose <c>content</c> can be either a plain string or an array of
/// OpenAI-style content blocks (text + image_url), enabling multimodal requests.
/// </summary>
public record ChatMessage(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] object? Content,
    [property: JsonPropertyName("tool_calls")] List<LlmToolCall>? ToolCalls = null,
    [property: JsonPropertyName("tool_call_id")] string? ToolCallId = null,
    [property: JsonPropertyName("reasoning_content")] string? ReasoningContent = null
)
{
    /// <summary>
    /// Extracts the plain-text answer from <see cref="Content"/>. The non-streaming
    /// chat.completion response deserializes <c>content</c> into <see cref="Content"/> as a
    /// <see cref="JsonElement"/> (because the property type is <c>object</c>), so a bare
    /// <c>Content as string</c> cast returns null and silently drops the answer.
    /// </summary>
    [JsonIgnore]
    public string? Text => Content switch
    {
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } el => el.GetString(),
        _ => null
    };
}

public record LlmToolCall(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("function")] LlmFunctionCall Function
);

public record LlmFunctionCall(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("arguments")] string Arguments
);

/// <summary>OpenAI-format content block: text or image_url.</summary>
public record ContentBlock(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("text")] string? Text = null,
    [property: JsonPropertyName("image_url")] ImageUrlContent? ImageUrl = null
);

public record ImageUrlContent(
    [property: JsonPropertyName("url")] string Url
);

public static class ChatMessageFactory
{
    /// <summary>
    /// Builds the first user message. Every image attachment the model can consume is packed as an
    /// image_url content block alongside the text.
    /// <para>
    /// ATTACHMENT_MEDIA: an attachment is an image when its bytes say so, not merely when the client
    /// declared an image MIME — Android pickers and some browsers send photos as
    /// application/octet-stream, and such a photo used to disappear from the model's view. The data
    /// URL carries the content-derived MIME because the provider detects the format from the bytes.
    /// </para>
    /// </summary>
    public static ChatMessage User(string prompt, IReadOnlyList<TaskAttachment>? attachments = null)
    {
        var images = new List<(string ContentType, string Base64)>();
        foreach (var attachment in attachments ?? Array.Empty<TaskAttachment>())
        {
            var contentType = AttachmentMedia.ModelImageType(attachment);
            var base64 = attachment.ContentBase64?.Trim();
            if (contentType is null || string.IsNullOrEmpty(base64))
                continue;
            images.Add((contentType, base64));
        }

        if (images.Count == 0)
        {
            return new ChatMessage("user", prompt);
        }

        var blocks = new List<ContentBlock> { new("text", prompt) };
        foreach (var (contentType, base64) in images)
        {
            blocks.Add(new ContentBlock("image_url", ImageUrl: new ImageUrlContent($"data:{contentType};base64,{base64}")));
        }

        return new ChatMessage("user", blocks);
    }
}

public record LlmChatRequest(
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("messages")] List<ChatMessage> Messages,
    [property: JsonPropertyName("tools")] List<object>? Tools = null,
    [property: JsonPropertyName("tool_choice")] string? ToolChoice = null,
    [property: JsonPropertyName("temperature")] double Temperature = 0.2,
    [property: JsonPropertyName("stream")] bool? Stream = null,
    [property: JsonPropertyName("reasoning_effort")] string? ReasoningEffort = null,
    [property: JsonPropertyName("thinking")] ThinkingConfig? Thinking = null,
    [property: JsonPropertyName("max_tokens")] int? MaxTokens = null,
    // STREAM_USAGE: добавлено 2026-09-20 — makes the upstream emit a final usage chunk on a
    // streamed response, so streamed turns still report total_tokens for budget accounting.
    [property: JsonPropertyName("stream_options")] StreamOptionsConfig? StreamOptions = null
);

/// <summary>OpenAI-compatible streaming options.</summary>
public record StreamOptionsConfig(
    [property: JsonPropertyName("include_usage")] bool IncludeUsage
);

/// <summary>
/// Explicit on/off switch for a model that supports reasoning. <c>reasoning_effort</c> only
/// controls the depth once thinking is enabled; this field controls whether it reasons at all.
/// </summary>
public record ThinkingConfig(
    [property: JsonPropertyName("type")] string Type
);

public record LlmChatResponse(
    [property: JsonPropertyName("choices")] List<LlmChoice> Choices,
    [property: JsonPropertyName("usage")] LlmUsage? Usage = null
);

public record LlmChoice(
    [property: JsonPropertyName("message")] ChatMessage Message,
    [property: JsonPropertyName("finish_reason")] string? FinishReason
);

// SUBSCRIPTION_TIERS: добавлено 2026-09-17
// DEEPSEEK_CACHE: изменено 2026-10-06 — добавлены поля кэша префикса. DeepSeek кэширует общий
// префикс запроса автоматически; prompt_cache_hit_tokens — сколько входных токенов взято из кэша
// (дешевле, но в total_tokens всё равно учтены), prompt_cache_miss_tokens — сколько оплачено
// полностью. Логируем их, чтобы видеть, работает ли кэш и насколько большой префикс уходит заново.
public record LlmUsage(
    [property: JsonPropertyName("total_tokens")] int TotalTokens,
    [property: JsonPropertyName("prompt_tokens")] int PromptTokens = 0,
    [property: JsonPropertyName("completion_tokens")] int CompletionTokens = 0,
    [property: JsonPropertyName("prompt_cache_hit_tokens")] int PromptCacheHitTokens = 0,
    [property: JsonPropertyName("prompt_cache_miss_tokens")] int PromptCacheMissTokens = 0,
    // Формат OpenAI для кэша — на случай другого совместимого апстрима или прокси.
    [property: JsonPropertyName("prompt_tokens_details")] LlmPromptTokensDetails? PromptTokensDetails = null
);

public record LlmPromptTokensDetails([property: JsonPropertyName("cached_tokens")] int CachedTokens = 0);

/// <summary>Result of a non-streaming chat completion: the message plus token usage.</summary>
public record LlmChatResult(ChatMessage Message, int TotalTokens, LlmTokenUsage? Usage = null, string? FinishReason = null);

// PRICED_BILLING: добавлено 2026-10-06
/// <summary>
/// Разбивка токенов одного хода модели для оплаты «по цене». Цены DeepSeek различаются в разы:
/// вход без кэша — базовый, вход с попаданием в кэш — ~2% от него, выход — ~4×. Поэтому бюджет
/// тарифа считает не сырой <c>total_tokens</c>, а взвешенную сумму (см. SubscriptionService).
/// </summary>
public record LlmTokenUsage(long CachedInput = 0, long UncachedInput = 0, long Output = 0)
{
    /// <summary>Сырая сумма токенов хода (как её вернул апстрим).</summary>
    public long Total => CachedInput + UncachedInput + Output;

    public bool IsEmpty => CachedInput == 0 && UncachedInput == 0 && Output == 0;
}

/// <summary>A single streamed delta: answer content and/or reasoning content, plus the optional finish reason, any completed tool calls, and the upstream token usage (final chunk only).</summary>
public record StreamDelta(
    string? Content = null,
    string? Reasoning = null,
    string? FinishReason = null,
    List<LlmToolCall>? ToolCalls = null,
    // STREAM_USAGE: добавлено 2026-09-20
    int? TotalTokens = null,
    // PRICED_BILLING: добавлено 2026-10-06 — разбивка для оплаты «по цене» (приходит в usage-чанке).
    LlmTokenUsage? Usage = null);
