using System.Text.Json;
using System.Text.Json.Serialization;
using Yardstick.Models;

namespace Yardstick.Running;

/// <summary>Everything one run produced, as saved to disk.</summary>
public sealed record RunResult(
    string Id,
    string Suite,
    string SuiteFingerprint,
    string Model,
    string ModelId,
    DateTimeOffset StartedUtc,
    double DurationSeconds,
    int Repeat,
    IReadOnlyList<CaseResult> Cases)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public RunSummary Summary => RunSummary.Of(this);

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, Json));
    }

    public static RunResult Load(string path)
    {
        if (!File.Exists(path)) throw new Suites.SuiteException($"Run file not found: {path}");
        try
        {
            return JsonSerializer.Deserialize<RunResult>(File.ReadAllText(path), Json) is { Cases: not null } run
                ? run
                : throw new Suites.SuiteException($"{path} is not a Yardstick run.");
        }
        catch (JsonException)
        {
            throw new Suites.SuiteException($"{path} is not a Yardstick run.");
        }
    }
}

public sealed record CaseResult(string Id, string Fingerprint, string Prompt, IReadOnlyList<string> Tags, IReadOnlyList<AttemptResult> Attempts)
{
    /// <summary>The share of tries that passed every check.</summary>
    public double PassRate => Attempts.Count == 0 ? 0 : Attempts.Count(attempt => attempt.Passed) / (double)Attempts.Count;

    public CaseStatus Status => PassRate switch
    {
        1 => CaseStatus.Passed,
        0 => CaseStatus.Failed,
        // Right on some tries and wrong on others: the model is not reliable on this one.
        _ => CaseStatus.Flaky,
    };
}

public enum CaseStatus { Passed, Failed, Flaky }

/// <param name="Answer">What the model said. In a conversation, what it said last.</param>
/// <param name="LatencyMs">How long an answer took. In a conversation, the average over its answers.</param>
/// <param name="Error">Set when the model could not be asked at all. Such a try counts as a failure.</param>
/// <param name="Checks">Every check on this try. In a conversation they are all here, each named with its turn.</param>
/// <param name="Calls">The tools the model asked for, where it was given any.</param>
/// <param name="Turns">A conversation, turn by turn: what was said to the model and what it said back.</param>
public sealed record AttemptResult(
    string Answer, double LatencyMs, int? InputTokens, int? OutputTokens, bool FromCache, string? Error, IReadOnlyList<CheckResult> Checks,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ToolCall>? Calls = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<TurnResult>? Turns = null)
{
    public bool Passed => Error is null && Checks.All(check => check.Passed);
}

/// <param name="Role">Who spoke to the model: <c>user</c>, or <c>tool</c> for a tool's result.</param>
/// <param name="Reached">False when the conversation stopped before this turn, so the model was never asked.</param>
public sealed record TurnResult(
    string Role, string Said, string Answer,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ToolCall>? Calls,
    IReadOnlyList<CheckResult> Checks, double LatencyMs, bool Reached = true);

public sealed record CheckResult(string Check, bool Passed, string? Detail);

public sealed record RunSummary(int Cases, int Passed, int Failed, int Flaky, int Errors, double PassRate, double MedianLatencyMs, long InputTokens, long OutputTokens, int FromCache, int Attempts)
{
    public static RunSummary Of(RunResult run)
    {
        var attempts = run.Cases.SelectMany(testCase => testCase.Attempts).ToArray();
        var latencies = attempts.Where(attempt => attempt.Error is null).Select(attempt => attempt.LatencyMs).Order().ToArray();
        return new RunSummary(
            run.Cases.Count,
            run.Cases.Count(testCase => testCase.Status == CaseStatus.Passed),
            run.Cases.Count(testCase => testCase.Status == CaseStatus.Failed),
            run.Cases.Count(testCase => testCase.Status == CaseStatus.Flaky),
            attempts.Count(attempt => attempt.Error is not null),
            run.Cases.Count == 0 ? 0 : run.Cases.Average(testCase => testCase.PassRate),
            latencies.Length == 0 ? 0 : latencies[latencies.Length / 2],
            attempts.Sum(attempt => (long)(attempt.InputTokens ?? 0)),
            attempts.Sum(attempt => (long)(attempt.OutputTokens ?? 0)),
            attempts.Count(attempt => attempt.FromCache),
            attempts.Length);
    }
}
