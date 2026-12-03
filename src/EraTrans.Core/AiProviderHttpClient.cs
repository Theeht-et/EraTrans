using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EraTrans.Core;

public sealed record AiChatMessage(string Role, string Content);

public sealed record AiChatCompletionResult(
    string Content,
    string? ReasoningContent = null);

/// <summary>
/// Captures reasoning content produced during an async AI request so the
/// surrounding log store can persist it without breaking IAiChatCompletionClient.
/// </summary>
internal static class AiReasoningCaptureContext
{
    private sealed class CaptureBox(string logId)
    {
        public string LogId { get; } = logId;
        public string? ReasoningContent { get; set; }
    }

    private static readonly AsyncLocal<CaptureBox?> Current = new();

    public static void Begin(string logId)
    {
        Current.Value = new CaptureBox(logId);
    }

    public static void Record(string? reasoningContent)
    {
        if (string.IsNullOrWhiteSpace(reasoningContent))
            return;

        if (Current.Value is CaptureBox box)
            box.ReasoningContent = reasoningContent;
    }

    public static string? Consume(string logId)
    {
        if (Current.Value is not CaptureBox box ||
            !string.Equals(box.LogId, logId, StringComparison.Ordinal))
        {
            return null;
        }

        Current.Value = null;
        return box.ReasoningContent;
    }
}

public sealed record AiProviderHttpRequestDetails(
    string Method,
    string Endpoint,
    string JsonBody,
    string? AuthenticationHeaderName,
    string? AuthenticationHeaderValue,
    string? VersionHeaderName,
    string? VersionHeaderValue);

public static class AiProviderHttpRequestFactory
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// Builds a Chat Completions request. The reasoning argument overrides the
    /// provider's saved choice; omitting it uses whatever the user selected in
    /// the dictionary editor (Auto by default, which writes nothing).
    /// Streaming is enabled by default to avoid intermediate proxy/gateway timeouts.
    /// </summary>
    public static AiProviderHttpRequestDetails Create(
        AiProviderProfile profile,
        string systemPrompt,
        string userPrompt,
        AiReasoningOptions? reasoning = null,
        bool stream = true) =>
        Create(
            profile,
            [
                new AiChatMessage("system", systemPrompt),
                new AiChatMessage("user", userPrompt)
            ],
            reasoning,
            stream);

    /// <summary>
    /// Builds a multi-turn Chat Completions request from an ordered message list.
    /// </summary>
    public static AiProviderHttpRequestDetails Create(
        AiProviderProfile profile,
        IReadOnlyList<AiChatMessage> messages,
        AiReasoningOptions? reasoning = null,
        bool stream = true)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Count == 0)
            throw new ArgumentException("聊天消息列表不能为空。", nameof(messages));

        string endpoint = AiProviderProfileValidator.BuildApiEndpoint(
            profile.BaseUrl, profile.ChatCompletionsPath, "/chat/completions");

        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["model"] = profile.Model,
            ["messages"] = messages.Select(message => new { role = message.Role, content = message.Content }).ToArray(),
            ["stream"] = stream
        };

        AiReasoning.Apply(
            payload,
            profile.BaseUrl,
            reasoning ?? AiReasoningSettingsStore.ResolveForProvider(profile.Id));

        string json = JsonSerializer.Serialize(payload, JsonOptions);

        string apiKey = profile.ApiKey.Trim();
        string? authHeaderName = string.IsNullOrEmpty(apiKey) ? null : "Authorization";
        string? authHeaderValue = string.IsNullOrEmpty(apiKey) ? null : "Bearer " + apiKey;

        return new AiProviderHttpRequestDetails(
            "POST", endpoint, json,
            authHeaderName, authHeaderValue, null, null);
    }
}

/// <summary>
/// Sends translation requests using the single supported OpenAI Chat Completions format.
/// Uses SSE streaming by default (with automatic non-streaming fallback if rejected) and
/// captures model reasoning content when provided.
/// </summary>
public sealed class OpenAiCompatibleChatCompletionClient : IAiChatCompletionClient
{
    private static readonly TimeSpan DefaultResponseHeadersTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan DefaultStreamIdleTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan DefaultTotalRequestTimeout = TimeSpan.FromMinutes(15);

    private static readonly Regex ThinkBlockRegex = new(
        @"<think>(.*?)</think>",
        RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);

    private static readonly HttpClient SharedHttpClient = new()
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    private readonly HttpClient _httpClient;

    public OpenAiCompatibleChatCompletionClient(HttpClient? httpClient = null)
    {
        _httpClient = httpClient ?? SharedHttpClient;
    }

    public Task<string> CompleteAsync(
        AiProviderProfile profile,
        string systemPrompt,
        string userPrompt,
        CancellationToken cancellationToken = default) =>
        CompleteAsync(profile, systemPrompt, userPrompt, reasoning: null, cancellationToken);

    public Task<string> CompleteAsync(
        AiProviderProfile profile,
        string systemPrompt,
        string userPrompt,
        AiReasoningOptions? reasoning,
        CancellationToken cancellationToken = default) =>
        CompleteAsync(
            profile,
            [
                new AiChatMessage("system", systemPrompt),
                new AiChatMessage("user", userPrompt)
            ],
            reasoning,
            cancellationToken);

    public async Task<string> CompleteAsync(
        AiProviderProfile profile,
        IReadOnlyList<AiChatMessage> messages,
        AiReasoningOptions? reasoning = null,
        CancellationToken cancellationToken = default)
    {
        AiChatCompletionResult result = await CompleteWithDetailsAsync(
            profile, messages, reasoning, cancellationToken);
        return result.Content;
    }

    public async Task<AiChatCompletionResult> CompleteWithDetailsAsync(
        AiProviderProfile profile,
        IReadOnlyList<AiChatMessage> messages,
        AiReasoningOptions? reasoning = null,
        CancellationToken cancellationToken = default)
    {
        AiProviderProfileValidator.Validate(profile);

        AiChatCompletionResult result;
        try
        {
            result = await SendRequestAsync(profile, messages, reasoning, stream: true, cancellationToken);
        }
        catch (HttpRequestException ex) when (IsStreamingUnsupportedError(ex))
        {
            result = await SendRequestAsync(profile, messages, reasoning, stream: false, cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(result.ReasoningContent))
        {
            string apiKey = profile.ApiKey.Trim();
            string safeReasoning = string.IsNullOrEmpty(apiKey)
                ? result.ReasoningContent
                : result.ReasoningContent.Replace(apiKey, "[已隐藏]", StringComparison.Ordinal);
            AiReasoningCaptureContext.Record(safeReasoning);
        }

        return result;
    }

    private async Task<AiChatCompletionResult> SendRequestAsync(
        AiProviderProfile profile,
        IReadOnlyList<AiChatMessage> messages,
        AiReasoningOptions? reasoning,
        bool stream,
        CancellationToken cancellationToken)
    {
        AiProviderHttpRequestDetails details =
            AiProviderHttpRequestFactory.Create(profile, messages, reasoning, stream);

        using var request = new HttpRequestMessage(HttpMethod.Post, details.Endpoint);
        request.Content = new StringContent(details.JsonBody, Encoding.UTF8, "application/json");
        if (stream)
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        string apiKey = profile.ApiKey.Trim();
        if (!string.IsNullOrEmpty(apiKey))
        {
            request.Headers.Authorization =
                new AuthenticationHeaderValue("Bearer", apiKey);
        }

        using var totalTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        totalTimeoutCts.CancelAfter(DefaultTotalRequestTimeout);

        HttpResponseMessage response;
        try
        {
            using var headersTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(totalTimeoutCts.Token);
            headersTimeoutCts.CancelAfter(DefaultResponseHeadersTimeout);

            response = await _httpClient.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, headersTimeoutCts.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"AI 接口响应超时（等待服务端返回响应头超过 {(int)DefaultResponseHeadersTimeout.TotalSeconds} 秒或触发客户端超时）。请求地址：{details.Endpoint}",
                ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                string errorBody = await ReadAsStringWithTimeoutAsync(
                    response.Content, totalTimeoutCts.Token, cancellationToken, details.Endpoint);
                throw BuildHttpStatusException(response, errorBody, details.Endpoint);
            }

            string? mediaType = response.Content.Headers.ContentType?.MediaType;
            bool isEventStream = string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase);

            if (isEventStream)
            {
                return await ReadSseResponseAsync(
                    response.Content, totalTimeoutCts.Token, cancellationToken, details.Endpoint);
            }

            string responseBody = await ReadAsStringWithTimeoutAsync(
                response.Content, totalTimeoutCts.Token, cancellationToken, details.Endpoint);

            if (LooksLikeSsePayload(responseBody))
                return ParseSsePayload(responseBody, details.Endpoint);

            return ParseChatCompletionDetails(responseBody);
        }
    }

    private static async Task<string> ReadAsStringWithTimeoutAsync(
        HttpContent content,
        CancellationToken totalToken,
        CancellationToken callerToken,
        string endpoint)
    {
        try
        {
            using var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(totalToken);
            readTimeoutCts.CancelAfter(DefaultStreamIdleTimeout);
            return await content.ReadAsStringAsync(readTimeoutCts.Token);
        }
        catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"AI 接口读取响应正文超时。请求地址：{endpoint}",
                ex);
        }
    }

    private static async Task<AiChatCompletionResult> ReadSseResponseAsync(
        HttpContent content,
        CancellationToken totalToken,
        CancellationToken callerToken,
        string endpoint)
    {
        Stream stream;
        try
        {
            using var openTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(totalToken);
            openTimeoutCts.CancelAfter(DefaultStreamIdleTimeout);
            stream = await content.ReadAsStreamAsync(openTimeoutCts.Token);
        }
        catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"AI 流式响应打开超时。请求地址：{endpoint}",
                ex);
        }

        await using var ownedStream = stream;
        using var reader = new StreamReader(ownedStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

        var contentBuilder = new StringBuilder();
        var reasoningBuilder = new StringBuilder();

        while (true)
        {
            string? line;
            try
            {
                using var idleTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(totalToken);
                idleTimeoutCts.CancelAfter(DefaultStreamIdleTimeout);
                line = await reader.ReadLineAsync(idleTimeoutCts.Token);
            }
            catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"AI 流式响应中断或空闲超时（超过 {(int)DefaultStreamIdleTimeout.TotalSeconds} 秒未收到新数据）。请求地址：{endpoint}",
                    ex);
            }

            if (line is null)
                break;

            ProcessSseLine(line, contentBuilder, reasoningBuilder, endpoint);
        }

        return FinalizeCompletionResult(contentBuilder.ToString(), reasoningBuilder.ToString());
    }

    public static AiChatCompletionResult ParseSsePayload(string ssePayload, string? endpoint = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ssePayload);

        var contentBuilder = new StringBuilder();
        var reasoningBuilder = new StringBuilder();

        using var reader = new StringReader(ssePayload);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            ProcessSseLine(line, contentBuilder, reasoningBuilder, endpoint ?? "");
        }

        return FinalizeCompletionResult(contentBuilder.ToString(), reasoningBuilder.ToString());
    }

    private static void ProcessSseLine(
        string line,
        StringBuilder contentBuilder,
        StringBuilder reasoningBuilder,
        string endpoint)
    {
        string trimmed = line.Trim();
        if (trimmed.Length == 0 || trimmed.StartsWith(':'))
            return;

        if (!trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return;

        string data = trimmed[5..].Trim();
        if (data.Length == 0 || string.Equals(data, "[DONE]", StringComparison.OrdinalIgnoreCase))
            return;

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(data);
        }
        catch (JsonException)
        {
            // Ignore malformed keep-alive or non-JSON SSE events.
            return;
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (TryGetProperty(root, "error", out JsonElement errorElement) &&
                errorElement.ValueKind != JsonValueKind.Null)
            {
                string? providerMessage = TryReadApiErrorElement(errorElement);
                string message = string.IsNullOrWhiteSpace(providerMessage)
                    ? "服务商在流式响应中返回了错误。"
                    : $"服务商在流式响应中返回错误：{providerMessage}";
                if (!string.IsNullOrWhiteSpace(endpoint))
                    message += $" 请求地址：{endpoint}";
                throw new HttpRequestException(message);
            }

            if (!TryGetProperty(root, "choices", out JsonElement choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
            {
                return;
            }

            JsonElement firstChoice = choices[0];
            if (TryGetProperty(firstChoice, "delta", out JsonElement delta) &&
                delta.ValueKind == JsonValueKind.Object)
            {
                AppendReasoningFromObject(delta, reasoningBuilder);
                AppendContentFromObject(delta, contentBuilder);
            }
            else if (TryGetProperty(firstChoice, "message", out JsonElement message) &&
                     message.ValueKind == JsonValueKind.Object)
            {
                AppendReasoningFromObject(message, reasoningBuilder);
                AppendContentFromObject(message, contentBuilder);
            }
        }
    }

    public static string ParseChatCompletionResponse(string json) =>
        ParseChatCompletionDetails(json).Content;

    public static AiChatCompletionResult ParseChatCompletionDetails(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        if (!TryGetProperty(root, "choices", out JsonElement choices) ||
            choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() == 0 ||
            !TryGetProperty(choices[0], "message", out JsonElement message) ||
            !TryGetProperty(message, "content", out JsonElement content))
            throw new InvalidDataException(
                "OpenAI Chat Completions 响应中没有 choices[0].message.content。");

        string result = ExtractTextFromElement(content, throwOnUnexpectedKind: true);

        var reasoningBuilder = new StringBuilder();
        AppendReasoningFromObject(message, reasoningBuilder);

        return FinalizeCompletionResult(result, reasoningBuilder.ToString());
    }

    private static AiChatCompletionResult FinalizeCompletionResult(string rawContent, string rawReasoning)
    {
        string content = rawContent;
        string? reasoning = string.IsNullOrWhiteSpace(rawReasoning) ? null : rawReasoning.Trim();

        // Fallback: some self-hosted reasoning models embed <think>...</think> directly inside content.
        if (reasoning is null && content.Contains("<think>", StringComparison.OrdinalIgnoreCase))
        {
            MatchCollection matches = ThinkBlockRegex.Matches(content);
            if (matches.Count > 0)
            {
                string extractedReasoning = string.Join(
                    Environment.NewLine + Environment.NewLine,
                    matches
                        .Select(m => m.Groups[1].Value.Trim())
                        .Where(s => s.Length > 0));
                string strippedContent = ThinkBlockRegex.Replace(content, string.Empty).Trim();

                if (!string.IsNullOrWhiteSpace(strippedContent))
                {
                    content = strippedContent;
                    if (!string.IsNullOrWhiteSpace(extractedReasoning))
                        reasoning = extractedReasoning;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(content))
            throw new InvalidDataException("服务商没有返回可用的文本内容。");

        return new AiChatCompletionResult(content, reasoning);
    }

    private static void AppendContentFromObject(JsonElement container, StringBuilder builder)
    {
        if (!TryGetProperty(container, "content", out JsonElement content) ||
            content.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return;
        }

        string text = ExtractTextFromElement(content, throwOnUnexpectedKind: false);
        if (text.Length > 0)
            builder.Append(text);
    }

    private static void AppendReasoningFromObject(JsonElement container, StringBuilder builder)
    {
        if (TryGetProperty(container, "reasoning_content", out JsonElement reasoningContent) &&
            reasoningContent.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
        {
            string text = ExtractTextFromElement(reasoningContent, throwOnUnexpectedKind: false);
            if (text.Length > 0)
            {
                builder.Append(text);
                return;
            }
        }

        if (TryGetProperty(container, "reasoning", out JsonElement reasoning) &&
            reasoning.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
        {
            string text = ExtractTextFromElement(reasoning, throwOnUnexpectedKind: false);
            if (text.Length > 0)
                builder.Append(text);
        }
    }

    private static string ExtractTextFromElement(JsonElement element, bool throwOnUnexpectedKind)
    {
        if (element.ValueKind == JsonValueKind.String)
            return element.GetString() ?? "";

        if (element.ValueKind == JsonValueKind.Array)
        {
            return string.Concat(element.EnumerateArray()
                .Where(part => part.ValueKind == JsonValueKind.Object &&
                               TryGetProperty(part, "text", out JsonElement text) &&
                               text.ValueKind == JsonValueKind.String)
                .Select(part => TryGetProperty(part, "text", out JsonElement text)
                    ? text.GetString() ?? ""
                    : ""));
        }

        if (throwOnUnexpectedKind)
            throw new InvalidDataException("服务商返回的 message.content 不是文本内容。");

        return "";
    }

    private static bool LooksLikeSsePayload(string body)
    {
        string trimmed = body.TrimStart();
        return trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("event:", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsStreamingUnsupportedError(HttpRequestException ex)
    {
        if (ex.StatusCode is not (HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity))
            return false;

        string message = ex.Message;
        return message.Contains("stream", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("sse", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("流式", StringComparison.Ordinal);
    }

    private static HttpRequestException BuildHttpStatusException(
        HttpResponseMessage response,
        string responseBody,
        string endpoint)
    {
        string? providerMessage = TryReadApiError(responseBody);
        string message = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized =>
                "服务商拒绝了身份认证（HTTP 401）。本程序当前发送 Authorization: Bearer <API Key>。" +
                "请检查 API Key 是否正确、是否已失效、Base URL/地区是否正确，以及该服务商是否要求其他认证请求头或原生协议。" +
                "若服务商要求 api-key 等非 Bearer 认证，本版本目前不支持，不能仅靠更换模型解决。",
            HttpStatusCode.Forbidden =>
                "服务商拒绝了访问权限（HTTP 403）。API Key 可能有效，但当前账号、模型或套餐没有此接口的调用权限。",
            HttpStatusCode.NotFound =>
                "服务商找不到该 API 路径（HTTP 404）。请检查 Base URL、API 路径和服务商文档中的接口版本。",
            _ => $"服务商返回 HTTP {(int)response.StatusCode} {response.ReasonPhrase}。"
        };

        if (!string.IsNullOrWhiteSpace(providerMessage))
            message += $" 服务商返回：{providerMessage}";
        message += $" 请求地址：{endpoint}";
        return new HttpRequestException(message, inner: null, statusCode: response.StatusCode);
    }

    private static string? TryReadApiError(string json)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            if (TryGetProperty(document.RootElement, "error", out JsonElement error))
                return TryReadApiErrorElement(error);
        }
        catch (JsonException)
        {
            // For non-JSON error bodies, the HTTP status is more reliable.
        }
        return null;
    }

    private static string? TryReadApiErrorElement(JsonElement error)
    {
        if (error.ValueKind == JsonValueKind.String)
            return error.GetString();
        if (error.ValueKind == JsonValueKind.Object &&
            TryGetProperty(error, "message", out JsonElement message) &&
            message.ValueKind == JsonValueKind.String)
            return message.GetString();
        return null;
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }
}
