using Yardstick.Checks;

namespace Yardstick.Suites;

/// <summary>A set of questions for a model, each with the checks its answer has to pass.</summary>
public sealed record Suite(
    string Name,
    string? System,
    double? Temperature,
    int? MaxTokens,
    string? JudgeModel,
    IReadOnlyList<TestCase> Cases)
{
    /// <summary>Changes whenever a prompt or check does, so two runs can tell whether they sat the same test.</summary>
    public string Fingerprint => Hashing.Short(string.Join('\n', Cases.Select(testCase => testCase.Fingerprint)) + System);
}

public sealed record TestCase(
    string Id,
    IReadOnlyList<ChatMessage> Messages,
    IReadOnlyList<ICheck> Checks,
    IReadOnlyList<string> Tags,
    string? System,
    double? Temperature,
    int? MaxTokens)
{
    public string Prompt => Messages[^1].Content;

    public string Fingerprint =>
        Hashing.Short(string.Join('\u001f', Messages.Select(message => message.Role + ":" + message.Content)) + '\u001e' + string.Join('\u001f', Checks.Select(check => check.Description)) + System);
}

public sealed record ChatMessage(string Role, string Content);

public static class Hashing
{
    public static string Short(string text) => Full(text)[..12];

    public static string Full(string text) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
}
