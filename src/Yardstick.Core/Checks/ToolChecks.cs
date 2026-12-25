using System.Text.Json;
using Yardstick.Models;

namespace Yardstick.Checks;

/// <summary>
/// The model must ask for this tool, with these values. Only a real tool call counts: a model that
/// writes the call out as text in its answer has not called anything, and the code waiting for the
/// call would never see it.
/// </summary>
public sealed class CallsCheck(string tool, IReadOnlyDictionary<string, object?> with) : ICheck
{
    public string Description => with.Count == 0
        ? $"calls {tool}"
        : $"calls {tool} with " + string.Join(", ", with.Select(pair => $"{pair.Key} = {JsonCheck.Show(pair.Value)}"));

    public ValueTask<CheckOutcome> EvaluateAsync(CheckContext context, CancellationToken cancellation)
    {
        var calls = context.Answer.ToolCalls ?? [];
        if (calls.Count == 0) return new(CheckOutcome.Fail("It called no tool. " + ToolCalls.Said(context.Answer.Text)));

        var named = calls.Where(call => string.Equals(call.Name, tool, StringComparison.Ordinal)).ToArray();
        if (named.Length == 0) return new(CheckOutcome.Fail($"It called {string.Join(" and ", calls.Select(call => call.Name).Distinct())} instead."));

        // Calling the tool twice is allowed for; the check passes if either call is right.
        string? firstProblem = null;
        foreach (var call in named)
        {
            var problem = Problem(call);
            if (problem is null) return new(CheckOutcome.Pass);
            firstProblem ??= problem;
        }
        return new(CheckOutcome.Fail(firstProblem!));
    }

    private string? Problem(ToolCall call)
    {
        JsonDocument arguments;
        try
        {
            arguments = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.Arguments) ? "{}" : call.Arguments);
        }
        catch (JsonException)
        {
            return $"What it passed is not valid JSON: {ToolCalls.Short(call.Arguments)}";
        }
        using (arguments)
        {
            foreach (var (path, wanted) in with)
            {
                if (!JsonCheck.TryFollow(arguments.RootElement, path, out var actual)) return $"It left out \"{path}\". It passed {ToolCalls.Short(call.Arguments)}";
                if (!JsonCheck.Same(actual, wanted)) return $"\"{path}\" was {actual.GetRawText()}.";
            }
        }
        return null;
    }
}

/// <summary>The model must answer in words and leave the tools alone.</summary>
public sealed class CallsNothingCheck : ICheck
{
    public string Description => "calls no tool";

    public ValueTask<CheckOutcome> EvaluateAsync(CheckContext context, CancellationToken cancellation) =>
        new(context.Answer.ToolCalls is { Count: > 0 } calls
            ? CheckOutcome.Fail($"It called {string.Join(" and ", calls.Select(ToolCalls.Show))}.")
            : CheckOutcome.Pass);
}

public static class ToolCalls
{
    /// <summary>A call as a person would write it: <c>book_court({"court": 5})</c>.</summary>
    public static string Show(ToolCall call) => $"{call.Name}({Short(call.Arguments)})";

    internal static string Short(string text)
    {
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length > 160 ? line[..160] + "…" : line;
    }

    internal static string Said(string answer) => string.IsNullOrWhiteSpace(answer) ? "It said nothing either." : $"It said: {Short(answer)}";
}
