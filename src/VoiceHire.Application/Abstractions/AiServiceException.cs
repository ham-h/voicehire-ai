namespace VoiceHire.Application.Abstractions;

public enum AiFailure
{
    NotConfigured,
    InvalidKey,
    QuotaExceeded,
    ModelNotFound,
    RateLimited,
    Unavailable
}

/// <summary>An AI provider call failed for a known reason. The message is safe to show; it never contains the key.</summary>
public class AiServiceException(AiFailure failure, string message, Exception? inner = null) : Exception(message, inner)
{
    public AiFailure Failure { get; } = failure;
}
