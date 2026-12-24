using Yardstick.Suites;

namespace Yardstick.Models;

/// <param name="Attempt">
/// Which try at this question this is, counting from zero. It has no effect on the model; it keeps
/// repeated tries apart in the cache so that asking three times gives three answers.
/// </param>
public sealed record ModelRequest(string? System, IReadOnlyList<ChatMessage> Messages, double? Temperature, int? MaxTokens, int Attempt);

public sealed record ModelAnswer(string Text, int? InputTokens, int? OutputTokens, double LatencyMs, bool FromCache = false);

public interface IModelClient
{
    Task<ModelAnswer> CompleteAsync(ModelRequest request, CancellationToken cancellation);
}

/// <summary>A model that could not be reached, or that refused the request.</summary>
public sealed class ModelException(string message, int? status = null, bool retryable = false, TimeSpan? retryAfter = null) : Exception(message)
{
    public int? Status { get; } = status;
    public bool Retryable { get; } = retryable;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
