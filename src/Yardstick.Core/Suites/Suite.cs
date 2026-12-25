using System.Text.Json;
using System.Text.Json.Serialization;
using Yardstick.Checks;
using Yardstick.Models;

namespace Yardstick.Suites;

/// <summary>A set of questions for a model, each with the checks its answer has to pass.</summary>
public sealed record Suite(
    string Name,
    string? System,
    double? Temperature,
    int? MaxTokens,
    string? JudgeModel,
    IReadOnlyList<TestCase> Cases,
    IReadOnlyList<ToolDefinition>? Tools = null)
{
    /// <summary>Changes whenever a prompt, a check or a tool does, so two runs can tell whether they sat the same test.</summary>
    public string Fingerprint => Hashing.Short(string.Join('\n', Cases.Select(testCase => testCase.Fingerprint)) + System
        + (Tools is null ? "" : JsonSerializer.Serialize(Tools)));
}

public sealed record TestCase(
    string Id,
    IReadOnlyList<ChatMessage> Messages,
    IReadOnlyList<ICheck> Checks,
    IReadOnlyList<string> Tags,
    string? System,
    double? Temperature,
    int? MaxTokens,
    IReadOnlyList<Turn>? Later = null)
{
    public string Prompt => Messages[^1].Content;

    /// <summary>True when the case carries on after the first answer.</summary>
    public bool IsConversation => Later is { Count: > 0 };

    public string Fingerprint =>
        Hashing.Short(string.Join('\u001f', Messages.Select(message => message.Role + ":" + message.Content)) + '\u001e' + string.Join('\u001f', Checks.Select(check => check.Description)) + System
            + (Later is null ? "" : string.Concat(Later.Select(turn => '\u001d' + turn.Role + ":" + turn.Content + '\u001e' + string.Join('\u001f', turn.Checks.Select(check => check.Description))))));
}

/// <summary>
/// What is said to the model after it has answered: the user's next message, or (role <c>tool</c>)
/// what a tool it called gave back. The checks are on what the model says next.
/// </summary>
public sealed record Turn(string Role, string Content, IReadOnlyList<ICheck> Checks);

/// <param name="ToolCalls">On a message from the assistant: the tools it asked for.</param>
/// <param name="ToolCallId">On a message with role <c>tool</c>: which call this is the result of.</param>
public sealed record ChatMessage(
    string Role, string Content,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ToolCall>? ToolCalls = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ToolCallId = null);

public static class Hashing
{
    public static string Short(string text) => Full(text)[..12];

    public static string Full(string text) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
}
