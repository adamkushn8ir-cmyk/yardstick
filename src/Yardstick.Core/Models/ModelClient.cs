using System.Text.Json.Serialization;
using Yardstick.Suites;

namespace Yardstick.Models;

/// <param name="Attempt">
/// Which try at this question this is, counting from zero. It has no effect on the model; it keeps
/// repeated tries apart in the cache so that asking three times gives three answers.
/// </param>
/// <param name="Tools">The tools the model may call. Left out of what is saved when there are none, so a plain question is filed in the cache exactly as it always was.</param>
public sealed record ModelRequest(
    string? System, IReadOnlyList<ChatMessage> Messages, double? Temperature, int? MaxTokens, int Attempt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ToolDefinition>? Tools = null);

/// <param name="ToolCalls">The tools the model asked to have called in place of, or beside, answering in words.</param>
public sealed record ModelAnswer(
    string Text, int? InputTokens, int? OutputTokens, double LatencyMs, bool FromCache = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ToolCall>? ToolCalls = null);

/// <summary>Something the model can ask to have done: its name, what it is for, and what it takes.</summary>
public sealed record ToolDefinition(string Name, string? Description, IReadOnlyList<ToolParameter> Parameters);

/// <param name="Type">string, number, integer or boolean.</param>
/// <param name="OneOf">The only values allowed, when there is a fixed set.</param>
public sealed record ToolParameter(string Name, string Type, string? Description, bool Required, IReadOnlyList<string>? OneOf);

/// <param name="Id">The provider's name for this call. The tool's result is sent back under it.</param>
/// <param name="Arguments">What the model passed, as the JSON it wrote.</param>
public sealed record ToolCall(string Id, string Name, string Arguments);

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
