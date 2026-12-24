using System.Diagnostics;
using Yardstick.Checks;
using Yardstick.Models;
using Yardstick.Suites;

namespace Yardstick.Running;

public sealed record RunOptions
{
    /// <summary>How many times each question is asked. More than once shows up answers that only sometimes pass.</summary>
    public int Repeat { get; init; } = 1;

    /// <summary>How many questions are in flight at once.</summary>
    public int Concurrency { get; init; } = 4;

    /// <summary>Only cases with one of these tags are run. Empty runs them all.</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];
}

public sealed class Runner(IModelClient model, IModelClient? judge = null, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public async Task<RunResult> RunAsync(Suite suite, ModelTarget target, RunOptions options, Action<CaseResult>? onCaseFinished = null, CancellationToken cancellation = default)
    {
        if (options.Repeat < 1) throw new SuiteException("--repeat must be at least 1.");
        if (options.Concurrency < 1) throw new SuiteException("--concurrency must be at least 1.");

        var cases = options.Tags.Count == 0 ? suite.Cases : [.. suite.Cases.Where(testCase => testCase.Tags.Intersect(options.Tags, StringComparer.OrdinalIgnoreCase).Any())];
        if (cases.Count == 0) throw new SuiteException($"No case is tagged {string.Join(" or ", options.Tags)}.");

        var started = _time.GetUtcNow();
        var clock = Stopwatch.StartNew();
        var results = new CaseResult[cases.Count];
        using var slots = new SemaphoreSlim(options.Concurrency);

        await Task.WhenAll(cases.Select(async (testCase, index) =>
        {
            var attempts = new AttemptResult[options.Repeat];
            for (var attempt = 0; attempt < options.Repeat; attempt++)
            {
                await slots.WaitAsync(cancellation);
                try
                {
                    attempts[attempt] = await AskAsync(suite, testCase, attempt, cancellation);
                }
                finally
                {
                    slots.Release();
                }
            }
            results[index] = new CaseResult(testCase.Id, testCase.Fingerprint, testCase.Prompt, testCase.Tags, attempts);
            onCaseFinished?.Invoke(results[index]);
        }));

        return new RunResult(
            $"{started:yyyyMMdd-HHmmss}-{target.Name}", suite.Name, suite.Fingerprint, target.Name, target.Model,
            started, clock.Elapsed.TotalSeconds, options.Repeat, results);
    }

    private async Task<AttemptResult> AskAsync(Suite suite, TestCase testCase, int attempt, CancellationToken cancellation)
    {
        var request = new ModelRequest(
            testCase.System ?? suite.System,
            testCase.Messages,
            testCase.Temperature ?? suite.Temperature,
            testCase.MaxTokens ?? suite.MaxTokens,
            attempt);

        ModelAnswer answer;
        try
        {
            answer = await model.CompleteAsync(request, cancellation);
        }
        catch (ModelException exception)
        {
            // One question failing to get through should not lose the answers to all the others.
            return new AttemptResult("", 0, null, null, false, exception.Message, []);
        }

        var context = new CheckContext(testCase.Prompt, answer, judge);
        var checks = new List<CheckResult>(testCase.Checks.Count);
        foreach (var check in testCase.Checks)
        {
            CheckOutcome outcome;
            try
            {
                outcome = await check.EvaluateAsync(context, cancellation);
            }
            catch (ModelException exception)
            {
                outcome = CheckOutcome.Fail($"The judge could not be asked: {exception.Message}");
            }
            checks.Add(new CheckResult(check.Description, outcome.Passed, outcome.Detail));
        }
        return new AttemptResult(answer.Text, answer.LatencyMs, answer.InputTokens, answer.OutputTokens, answer.FromCache, null, checks);
    }
}
