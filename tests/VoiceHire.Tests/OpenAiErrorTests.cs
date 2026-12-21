using System.Net;
using System.Net.Http.Headers;
using VoiceHire.Application.Abstractions;
using VoiceHire.Infrastructure.AI;

namespace VoiceHire.Tests;

public class OpenAiErrorTests
{
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, """{"error":{"message":"Incorrect API key provided: sk-proj-****abcd","code":"invalid_api_key"}}""", AiFailure.InvalidKey)]
    [InlineData(HttpStatusCode.TooManyRequests, """{"error":{"message":"You exceeded your current quota","type":"insufficient_quota","code":"insufficient_quota"}}""", AiFailure.QuotaExceeded)]
    [InlineData(HttpStatusCode.TooManyRequests, """{"error":{"message":"Rate limit reached","code":"rate_limit_exceeded"}}""", AiFailure.RateLimited)]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"message":"The model does not exist","code":"model_not_found"}}""", AiFailure.ModelNotFound)]
    [InlineData(HttpStatusCode.InternalServerError, "not json", AiFailure.Unavailable)]
    public void Maps_provider_errors_to_a_cause(HttpStatusCode status, string body, AiFailure expected)
    {
        var ex = OpenAiResponses.ToException(status, body, "gpt-test");

        Assert.Equal(expected, ex.Failure);
        Assert.DoesNotContain("sk-proj", ex.Message); // never echo key fragments
    }

    [Fact]
    public async Task Missing_key_fails_before_calling_the_provider()
    {
        using var http = new HttpClient(new FailIfCalledHandler()) { BaseAddress = new Uri("https://example.test/v1/") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "");

        var ex = await Assert.ThrowsAsync<AiServiceException>(() => OpenAiResponses.PostAsync(http, new { }, "gpt-test", default));
        Assert.Equal(AiFailure.NotConfigured, ex.Failure);
    }

    private sealed class FailIfCalledHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The provider must not be called without a key.");
    }
}
