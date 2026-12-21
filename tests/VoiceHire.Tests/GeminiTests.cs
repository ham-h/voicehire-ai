using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using VoiceHire.Application.Abstractions;
using VoiceHire.Domain.Enums;
using VoiceHire.Infrastructure;
using VoiceHire.Infrastructure.AI;
using VoiceHire.Infrastructure.AI.Gemini;

namespace VoiceHire.Tests;

public class GeminiTests
{
    // xUnit creates a new instance per test: reset the shared retry/busy state each time.
    public GeminiTests() => GeminiApi.BusyUntil.Clear();

    private static readonly IOptions<GeminiOptions> Options =Microsoft.Extensions.Options.Options.Create(new GeminiOptions { ApiKey = "test-key", TextInterviewModel = "gemini-test" });

    private static HttpClient Client(ScriptedHandler handler)
    {
        var http = new HttpClient(handler);
        GeminiApi.Configure(http, Options.Value);
        return http;
    }

    [Fact]
    public async Task Text_interviewer_answers_function_calls_and_echoes_the_model_turn_unchanged()
    {
        var handler = new ScriptedHandler(
            """{"candidates":[{"content":{"role":"model","parts":[{"functionCall":{"id":"call-1","name":"get_next_question","args":{"previous_answer":"none"}},"thoughtSignature":"sig-abc"}]}}]}""",
            """{"candidates":[{"content":{"role":"model","parts":[{"text":"Thinking...","thought":true},{"text":"Welcome! What is DI?"}]}}]}""");
        var model = new GeminiTextInterviewModel(Client(handler), Options);

        string? toolName = null, toolArgs = null;
        var reply = await model.RespondAsync("be an interviewer", [], (name, args) =>
        {
            (toolName, toolArgs) = (name, args);
            return Task.FromResult("""{"interview_over":false,"question":"What is DI?"}""");
        }, default);

        Assert.Equal("Welcome! What is DI?", reply); // thought parts are not shown
        Assert.Equal("get_next_question", toolName);
        Assert.Contains("none", toolArgs);

        Assert.Equal("models/gemini-test:generateContent", handler.Requests[0].Path);
        Assert.Equal("test-key", handler.Requests[0].ApiKey);

        var second = handler.Requests[1].Body;
        var contents = second["contents"]!.AsArray();
        var echoed = contents[^2]!;
        Assert.Equal("model", (string?)echoed["role"]);
        Assert.Equal("sig-abc", (string?)echoed["parts"]![0]!["thoughtSignature"]); // required by Gemini
        var fr = contents[^1]!["parts"]![0]!["functionResponse"]!;
        Assert.Equal("call-1", (string?)fr["id"]);
        Assert.Equal("What is DI?", (string?)fr["response"]!["question"]);
        Assert.NotNull(second["tools"]![0]!["functionDeclarations"]![0]!["parametersJsonSchema"]);
    }

    [Fact]
    public void Conversation_starts_with_the_user_and_alternates_roles()
    {
        var contents = GeminiTextInterviewModel.BuildContents(
        [
            new ChatMessage(Speaker.Interviewer, "Hello, first question?"),
            new ChatMessage(Speaker.Candidate, "Answer"),
            new ChatMessage(Speaker.Candidate, "More"),
            new ChatMessage(Speaker.Interviewer, "Next?")
        ]);

        var roles = contents.Select(c => (string?)c!["role"]).ToList();
        Assert.Equal(["user", "model", "user", "model"], roles);
        Assert.Equal(2, contents[2]!["parts"]!.AsArray().Count); // the two candidate messages merged
    }

    [Fact]
    public async Task Structured_client_sends_the_schema_and_parses_the_json()
    {
        var handler = new ScriptedHandler("""{"candidates":[{"content":{"parts":[{"text":"{\"questions\":[]}"}]}}]}""");
        var client = new GeminiStructuredJsonClient(Client(handler), Options);

        using var doc = await client.GetJsonAsync(AiTask.QuestionExtraction, "extract", "doc", "extracted_questions", new { type = "object" }, default);

        Assert.Equal(0, doc.RootElement.GetProperty("questions").GetArrayLength());
        var config = handler.Requests[0].Body["generationConfig"]!;
        Assert.Equal("application/json", (string?)config["responseMimeType"]);
        Assert.Equal("object", (string?)config["responseJsonSchema"]!["type"]);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"code":400,"message":"API key not valid. Please pass a valid API key.","status":"INVALID_ARGUMENT","details":[{"reason":"API_KEY_INVALID"}]}}""", AiFailure.InvalidKey)]
    [InlineData(HttpStatusCode.TooManyRequests, """{"error":{"code":429,"message":"Resource has been exhausted","status":"RESOURCE_EXHAUSTED"}}""", AiFailure.RateLimited)]
    [InlineData(HttpStatusCode.NotFound, """{"error":{"code":404,"message":"models/x is not found","status":"NOT_FOUND"}}""", AiFailure.ModelNotFound)]
    [InlineData(HttpStatusCode.Forbidden, """{"error":{"code":403,"message":"Permission denied","status":"PERMISSION_DENIED"}}""", AiFailure.InvalidKey)]
    public void Maps_gemini_errors_to_a_cause(HttpStatusCode status, string body, AiFailure expected) =>
        Assert.Equal(expected, GeminiApi.ToException(status, body, "gemini-test").Failure);

    [Fact]
    public async Task Overloaded_model_is_retried_then_explained()
    {
        GeminiApi.RetryDelays = [TimeSpan.Zero, TimeSpan.Zero];
        const string busy = """{"error":{"code":503,"message":"This model is currently experiencing high demand.","status":"UNAVAILABLE"}}""";

        var recovers = new StatusHandler((HttpStatusCode.ServiceUnavailable, busy), (HttpStatusCode.OK, """{"candidates":[]}"""));
        using var ok = await GeminiApi.GenerateContentAsync(Configured(recovers), "m", new { }, default);
        Assert.Equal(2, recovers.Calls);

        var stillBusy = new StatusHandler((HttpStatusCode.ServiceUnavailable, busy), (HttpStatusCode.ServiceUnavailable, busy), (HttpStatusCode.ServiceUnavailable, busy));
        var ex = await Assert.ThrowsAsync<AiServiceException>(() => GeminiApi.GenerateContentAsync(Configured(stillBusy), "m", new { }, default));
        Assert.Equal(3, stillBusy.Calls);
        Assert.Contains("busy", ex.Message);

        var badKey = new StatusHandler((HttpStatusCode.BadRequest, """{"error":{"message":"API key not valid","details":[{"reason":"API_KEY_INVALID"}]}}"""));
        await Assert.ThrowsAsync<AiServiceException>(() => GeminiApi.GenerateContentAsync(Configured(badKey), "m", new { }, default));
        Assert.Equal(1, badKey.Calls); // permanent errors are not retried
    }

    [Fact]
    public async Task Busy_model_falls_back_to_the_next_model()
    {
        GeminiApi.RetryDelays = [TimeSpan.Zero, TimeSpan.Zero];
        const string busy = """{"error":{"code":503,"status":"UNAVAILABLE"}}""";
        var handler = new StatusHandler((HttpStatusCode.ServiceUnavailable, busy), (HttpStatusCode.OK, """{"candidates":[]}"""));

        using var ok = await GeminiApi.GenerateContentAsync(Configured(handler), "primary", new { }, default, ["backup"]);

        // With a backup available, a busy model is not retried.
        Assert.Equal(["models/primary:generateContent", "models/backup:generateContent"], handler.Paths);
    }

    [Fact]
    public async Task A_model_that_never_answers_times_out_and_falls_back()
    {
        GeminiApi.RetryDelays = [TimeSpan.Zero];
        var handler = new HangsUntilModelHandler(answeringModel: "backup");

        using var ok = await GeminiApi.GenerateContentAsync(Configured(handler), "primary", new { }, default, ["backup"], TimeSpan.FromMilliseconds(100));

        // A timeout is not retried on the same model: it goes straight to the backup.
        Assert.Equal(["models/primary:generateContent", "models/backup:generateContent"], handler.Paths);

        // The next call goes straight to the backup while the primary is marked busy.
        handler.Paths.Clear();
        using var again = await GeminiApi.GenerateContentAsync(Configured(handler), "primary", new { }, default, ["backup"], TimeSpan.FromMilliseconds(100));
        Assert.Equal(["models/backup:generateContent"], handler.Paths);
        GeminiApi.BusyUntil.Clear();
    }

    [Fact]
    public async Task Timeouts_with_no_fallback_say_the_model_is_overloaded()
    {
        GeminiApi.RetryDelays = [TimeSpan.Zero];
        var ex = await Assert.ThrowsAsync<AiServiceException>(() =>
            GeminiApi.GenerateContentAsync(Configured(new HangsUntilModelHandler(answeringModel: "none")), "primary", new { }, default, null, TimeSpan.FromMilliseconds(100)));

        Assert.Contains("didn't answer", ex.Message);
    }

    private sealed class HangsUntilModelHandler(string answeringModel) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.Replace("/v1beta/", "");
            lock (Paths) Paths.Add(path);
            if (!path.Contains(answeringModel)) await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"candidates":[]}""", Encoding.UTF8, "application/json") };
        }
    }

    private static HttpClient Configured(HttpMessageHandler handler)
    {
        var http = new HttpClient(handler);
        GeminiApi.Configure(http, Options.Value);
        return http;
    }

    private sealed class StatusHandler(params (HttpStatusCode Status, string Body)[] responses) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Paths.Add(request.RequestUri!.AbsolutePath.Replace("/v1beta/", ""));
            var (status, body) = responses[Calls++];
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public async Task Missing_key_fails_before_calling_google()
    {
        var http = new HttpClient(new ScriptedHandler());
        GeminiApi.Configure(http, new GeminiOptions { ApiKey = "" });

        var ex = await Assert.ThrowsAsync<AiServiceException>(() => GeminiApi.GenerateContentAsync(http, "m", new { }, default));
        Assert.Equal(AiFailure.NotConfigured, ex.Failure);
    }

    [Theory]
    [InlineData("Gemini", typeof(GeminiStructuredJsonClient), typeof(GeminiTextInterviewModel))]
    [InlineData("OpenAI", typeof(OpenAiStructuredJsonClient), typeof(OpenAiTextInterviewModel))]
    [InlineData(null, typeof(OpenAiStructuredJsonClient), typeof(OpenAiTextInterviewModel))]
    public void Provider_setting_selects_the_implementation(string? provider, Type jsonClient, Type textModel)
    {
        var settings = new Dictionary<string, string?> { ["ConnectionStrings:DefaultConnection"] = "Server=unused" };
        if (provider is not null) settings["AI:Provider"] = provider;
        var services = new ServiceCollection().AddLogging()
            .AddInfrastructure(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();

        Assert.IsType(jsonClient, scope.ServiceProvider.GetRequiredService<IStructuredJsonClient>());
        Assert.IsType(textModel, scope.ServiceProvider.GetRequiredService<ITextInterviewModel>());
    }

    private sealed class ScriptedHandler(params string[] responses) : HttpMessageHandler
    {
        private int _next;
        public List<(string Path, string? ApiKey, JsonNode Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (_next >= responses.Length) throw new InvalidOperationException("Unexpected request to Gemini.");
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
            Requests.Add((request.RequestUri!.AbsolutePath.TrimStart('/').Replace("v1beta/", ""),
                request.Headers.TryGetValues(GeminiApi.ApiKeyHeader, out var v) ? v.Single() : null, body));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(responses[_next++], Encoding.UTF8, "application/json") };
        }
    }
}
