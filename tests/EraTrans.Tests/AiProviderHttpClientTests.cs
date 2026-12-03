using EraTrans.Core;
using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace EraTrans.Tests;

public sealed class AiProviderHttpClientTests
{
    [Fact]
    public async Task CompleteAsync_SendsOpenAiChatCompletionsRequest()
    {
        using var handler = new StubHandler(request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://api.example.com/v1/chat/completions", request.RequestUri?.ToString());
            Assert.Equal("Bearer api-secret", request.Headers.Authorization?.ToString());

            string body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            using JsonDocument json = JsonDocument.Parse(body);
            Assert.Equal("translation-model", json.RootElement.GetProperty("model").GetString());
            Assert.Equal("system prompt", json.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
            Assert.Equal("user prompt", json.RootElement.GetProperty("messages")[1].GetProperty("content").GetString());
            Assert.True(json.RootElement.GetProperty("stream").GetBoolean());
            Assert.DoesNotContain("api-secret", body);

            return JsonResponse(HttpStatusCode.OK,
                """{"choices":[{"message":{"role":"assistant","content":"translated reply"}}]}""");
        });
        using var httpClient = new HttpClient(handler);
        var client = new OpenAiCompatibleChatCompletionClient(httpClient);
        var profile = new AiProviderProfile
        {
            Name = "Test provider",
            BaseUrl = "https://api.example.com/v1",
            Model = "translation-model",
            ApiKey = "api-secret"
        };

        string reply = await client.CompleteAsync(profile, "system prompt", "user prompt");
        Assert.Equal("translated reply", reply);
    }

    [Fact]
    public void ParseChatCompletionResponse_AcceptsTextParts()
    {
        string response = OpenAiCompatibleChatCompletionClient.ParseChatCompletionResponse(
            """{"choices":[{"message":{"content":[{"type":"text","text":"part one"},{"type":"text","text":"part two"}]}}]}""");
        Assert.Equal("part onepart two", response);
    }

    [Fact]
    public void ParseChatCompletionResponse_IgnoresNonStringTextParts()
    {
        string response = OpenAiCompatibleChatCompletionClient.ParseChatCompletionResponse(
            """{"choices":[{"message":{"content":[{"type":"text","text":{"unexpected":"object"}},{"type":"text","text":"valid reply"},{"type":"image","image_url":"ignored"}]}}]}""");
        Assert.Equal("valid reply", response);
    }

    [Fact]
    public async Task CompleteAsync_ReportsProviderErrorAndHttpStatus()
    {
        using var handler = new StubHandler(_ =>
            JsonResponse(HttpStatusCode.Unauthorized, """{"error":{"message":"invalid API key"}}"""));
        using var httpClient = new HttpClient(handler);
        var client = new OpenAiCompatibleChatCompletionClient(httpClient);
        var profile = new AiProviderProfile
        {
            Name = "Test provider",
            BaseUrl = "https://api.example.com/v1",
            Model = "translation-model",
            ApiKey = "api-secret"
        };

        HttpRequestException error = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.CompleteAsync(profile, "system", "user"));
        Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
        Assert.Contains("服务商拒绝了身份认证", error.Message);
        Assert.Contains("Authorization: Bearer", error.Message);
        Assert.Contains("invalid API key", error.Message);
        Assert.Contains("https://api.example.com/v1/chat/completions", error.Message);
        Assert.DoesNotContain("api-secret", error.Message);
    }

    [Fact]
    public void RequestFactory_UsesOnlyOpenAiChatCompletionsFields()
    {
        var profile = new AiProviderProfile
        {
            Name = "Test",
            BaseUrl = "https://api.example.com/v1",
            Model = "model",
            ApiKey = "secret",
            ChatCompletionsPath = "/v2/custom-chat"
        };

        AiProviderHttpRequestDetails details =
            AiProviderHttpRequestFactory.Create(profile, "system", "user");

        Assert.Equal("POST", details.Method);
        Assert.Equal("https://api.example.com/v1/v2/custom-chat", details.Endpoint);
        Assert.Equal("Authorization", details.AuthenticationHeaderName);
        Assert.Equal("Bearer secret", details.AuthenticationHeaderValue);
        Assert.Null(details.VersionHeaderName);

        using JsonDocument body = JsonDocument.Parse(details.JsonBody);
        Assert.Equal("model", body.RootElement.GetProperty("model").GetString());
        Assert.Equal(2, body.RootElement.GetProperty("messages").GetArrayLength());
        Assert.True(body.RootElement.GetProperty("stream").GetBoolean());
        Assert.DoesNotContain("secret", details.JsonBody);
    }

    [Fact]
    public async Task CompleteWithDetailsAsync_ParsesSseReasoningAndContent()
    {
        using var handler = new StubHandler(_ =>
        {
            string sse = string.Join("\n",
            [
                "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"先分析语境，\"}}]}",
                "",
                "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"再确定译名。\"}}]}",
                "",
                "data: {\"choices\":[{\"delta\":{\"content\":\"{\\\"1\\\":\"}}]}",
                "",
                "data: {\"choices\":[{\"delta\":{\"content\":\"\\\"你好\\\"}\"}}]}",
                "",
                "data: [DONE]",
                ""
            ]);
            return SseResponse(sse);
        });
        using var httpClient = new HttpClient(handler);
        var client = new OpenAiCompatibleChatCompletionClient(httpClient);
        var profile = new AiProviderProfile
        {
            Name = "Test provider",
            BaseUrl = "https://api.example.com/v1",
            Model = "deepseek-reasoner",
            ApiKey = "api-secret"
        };

        AiChatCompletionResult result = await client.CompleteWithDetailsAsync(
            profile,
            [new AiChatMessage("system", "sys"), new AiChatMessage("user", "usr")]);

        Assert.Equal("""{"1":"你好"}""", result.Content);
        Assert.Equal("先分析语境，再确定译名。", result.ReasoningContent);
    }

    [Fact]
    public void ParseSsePayload_SupportsOpenRouterReasoningField()
    {
        string sse = string.Join("\n",
        [
            "data: {\"choices\":[{\"delta\":{\"reasoning\":\"step 1 -> \"}}]}",
            "data: {\"choices\":[{\"delta\":{\"reasoning\":\"step 2\"}}]}",
            "data: {\"choices\":[{\"delta\":{\"content\":\"final text\"}}]}",
            "data: [DONE]"
        ]);

        AiChatCompletionResult result = OpenAiCompatibleChatCompletionClient.ParseSsePayload(sse);

        Assert.Equal("final text", result.Content);
        Assert.Equal("step 1 -> step 2", result.ReasoningContent);
    }

    [Fact]
    public void ParseChatCompletionDetails_ExtractsMessageReasoningAndThinkTagFallback()
    {
        AiChatCompletionResult withField = OpenAiCompatibleChatCompletionClient.ParseChatCompletionDetails(
            """{"choices":[{"message":{"role":"assistant","reasoning_content":"思考 A","content":"译文 A"}}]}""");
        Assert.Equal("译文 A", withField.Content);
        Assert.Equal("思考 A", withField.ReasoningContent);

        AiChatCompletionResult withThinkTag = OpenAiCompatibleChatCompletionClient.ParseChatCompletionDetails(
            """{"choices":[{"message":{"role":"assistant","content":"<think>内部思考</think>\n译文 B"}}]}""");
        Assert.Equal("译文 B", withThinkTag.Content);
        Assert.Equal("内部思考", withThinkTag.ReasoningContent);
    }

    [Fact]
    public async Task CompleteWithDetailsAsync_FallsBackToNonStreamingWhenProviderRejectsStream()
    {
        var seenStreamFlags = new List<bool>();
        using var handler = new StubHandler(request =>
        {
            string body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            using JsonDocument json = JsonDocument.Parse(body);
            bool isStream = json.RootElement.GetProperty("stream").GetBoolean();
            seenStreamFlags.Add(isStream);

            if (isStream)
            {
                return JsonResponse(
                    HttpStatusCode.BadRequest,
                    """{"error":{"message":"stream parameter is not supported for this model"}}""");
            }

            return JsonResponse(
                HttpStatusCode.OK,
                """{"choices":[{"message":{"role":"assistant","content":"fallback reply"}}]}""");
        });
        using var httpClient = new HttpClient(handler);
        var client = new OpenAiCompatibleChatCompletionClient(httpClient);
        var profile = new AiProviderProfile
        {
            Name = "Test provider",
            BaseUrl = "https://api.example.com/v1",
            Model = "non-stream-model",
            ApiKey = "api-secret"
        };

        AiChatCompletionResult result = await client.CompleteWithDetailsAsync(
            profile,
            [new AiChatMessage("system", "sys"), new AiChatMessage("user", "usr")]);

        Assert.Equal([true, false], seenStreamFlags);
        Assert.Equal("fallback reply", result.Content);
    }

    [Fact]
    public async Task TranslateWindow_WithStreamingClient_PersistsRedactedReasoningAndLogsTimeoutAsFailed()
    {
        string root = Path.Combine(Path.GetTempPath(), "EraTransStreamLogTests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new AiTranslationLogStore(Path.Combine(root, "logs"));
            using var sseHandler = new StubHandler(_ => SseResponse(string.Join("\n",
            [
                "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"推理中提及 api-secret\"}}]}",
                "data: {\"choices\":[{\"delta\":{\"content\":\"{\\\"1\\\":\\\"测试译文\\\"}\"}}]}",
                "data: [DONE]"
            ])));
            using var sseHttp = new HttpClient(sseHandler);
            var service = new AiTranslationService(new OpenAiCompatibleChatCompletionClient(sseHttp), store);
            var profile = new AiProviderProfile
            {
                Name = "Test provider",
                BaseUrl = "https://api.example.com/v1",
                Model = "deepseek-reasoner",
                ApiKey = "api-secret"
            };
            var window = new TranslationWindow("@TEST", 1,
                [new WindowLine(1, "文本ERB\\A00001", "原文", "@TEST", Translate: true, Reference: false, Join: 0, InlineCondition: false, AltGroup: null)]);

            WindowTranslationOutcome outcome = await service.TranslateWindowAsync(profile, window);
            Assert.Equal("测试译文", Assert.Single(outcome.Translations).Translation);

            AiTranslationLogEntry okLog = Assert.Single(store.LoadAll());
            Assert.Equal(AiTranslationLogStatus.Succeeded, okLog.Status);
            Assert.Equal("推理中提及 [已隐藏]", okLog.ReasoningContent);
            Assert.DoesNotContain("api-secret", okLog.ReasoningContent);

            using var timeoutHandler = new StubHandler(_ =>
                throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing."));
            using var timeoutHttp = new HttpClient(timeoutHandler);
            var timeoutService = new AiTranslationService(new OpenAiCompatibleChatCompletionClient(timeoutHttp), store);

            TimeoutException timeoutEx = await Assert.ThrowsAsync<TimeoutException>(() =>
                timeoutService.TranslateWindowAsync(profile, window, cancellationToken: CancellationToken.None));
            Assert.Contains("超时", timeoutEx.Message);

            AiTranslationLogEntry failLog = store.LoadAll().First();
            Assert.Equal(AiTranslationLogStatus.Failed, failLog.Status);
            Assert.Equal(typeof(TimeoutException).FullName, failLog.ErrorType);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LocalBaseUrl_AllowsBlankApiKey_AndOmitsAuthorizationHeader()
    {
        Assert.True(AiProviderProfileValidator.IsLocalBaseUrl("http://localhost:11434/v1"));
        Assert.True(AiProviderProfileValidator.IsLocalBaseUrl("http://127.0.0.1:8080/v1"));
        Assert.True(AiProviderProfileValidator.IsLocalBaseUrl("http://[::1]:1234/v1"));
        Assert.False(AiProviderProfileValidator.IsLocalBaseUrl("https://api.openai.com/v1"));
        Assert.False(AiProviderProfileValidator.IsLocalBaseUrl(""));

        var localProfile = new AiProviderProfile
        {
            Name = "Local llama.cpp",
            BaseUrl = "http://127.0.0.1:8080/v1",
            Model = "hy-mt3-7b",
            ApiKey = ""
        };
        Assert.True(localProfile.IsReadyForTranslation);
        AiProviderProfileValidator.Validate(localProfile);

        AiProviderHttpRequestDetails details = AiProviderHttpRequestFactory.Create(localProfile, "sys", "usr");
        Assert.Null(details.AuthenticationHeaderName);
        Assert.Null(details.AuthenticationHeaderValue);

        bool sawAuthorizationHeader = true;
        using var handler = new StubHandler(req =>
        {
            sawAuthorizationHeader = req.Headers.Authorization is not null;
            return JsonResponse(HttpStatusCode.OK, """{"choices":[{"message":{"content":"ok"}}]}""");
        });
        using var http = new HttpClient(handler);
        var client = new OpenAiCompatibleChatCompletionClient(http);

        string reply = await client.CompleteAsync(localProfile, "sys", "usr");
        Assert.Equal("ok", reply);
        Assert.False(sawAuthorizationHeader);

        var remoteProfile = new AiProviderProfile
        {
            Name = "Remote",
            BaseUrl = "https://api.example.com/v1",
            Model = "gpt-test",
            ApiKey = ""
        };
        Assert.False(remoteProfile.IsReadyForTranslation);
        Assert.Throws<InvalidOperationException>(() => AiProviderProfileValidator.Validate(remoteProfile));
    }

    [Fact]
    public async Task LocalBaseUrl_WithApiKey_SendsBearerAuthorizationHeader()
    {
        var localProfile = new AiProviderProfile
        {
            Name = "Local with token",
            BaseUrl = "http://localhost:8080/v1",
            Model = "hy-mt3-7b",
            ApiKey = "local-token"
        };

        AiProviderHttpRequestDetails details = AiProviderHttpRequestFactory.Create(localProfile, "sys", "usr");
        Assert.Equal("Authorization", details.AuthenticationHeaderName);
        Assert.Equal("Bearer local-token", details.AuthenticationHeaderValue);

        string? capturedAuth = null;
        using var handler = new StubHandler(req =>
        {
            capturedAuth = req.Headers.Authorization?.ToString();
            return JsonResponse(HttpStatusCode.OK, """{"choices":[{"message":{"content":"ok"}}]}""");
        });
        using var http = new HttpClient(handler);
        var client = new OpenAiCompatibleChatCompletionClient(http);

        string reply = await client.CompleteAsync(localProfile, "sys", "usr");
        Assert.Equal("ok", reply);
        Assert.Equal("Bearer local-token", capturedAuth);
    }

    private static HttpResponseMessage SseResponse(string sse) =>
        new(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(
        Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(responseFactory(request));
        }
    }
}
