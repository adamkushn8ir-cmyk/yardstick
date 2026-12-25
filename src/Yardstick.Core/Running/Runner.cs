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
        var messages = new List<ChatMessage>(testCase.Messages);
        var turns = new List<TurnResult>();
        var all = new List<CheckResult>();
        ModelAnswer? last = null;
        long input = 0, output = 0;
        var (counted, cached) = (false, true);

        // The first turn is the case's own prompt; the rest, where there are any, each follow on from what the model just said.
        var asked = new List<Turn> { new("user", testCase.Prompt, testCase.Checks) };
        if (testCase.Later is not null) asked.AddRange(testCase.Later);

        for (var index = 0; index < asked.Count; index++)
        {
            var turn = asked[index];
            if (index > 0)
            {
                messages.Add(new ChatMessage("assistant", last!.Text, last.ToolCalls));
                if (turn.Role == "tool")
                {
                    if (last.ToolCalls is not { Count: > 0 } calls)
                    {
                        // There is nothing to hand a tool's result to, so the conversation ends here.
                        var none = new CheckResult("answers the tool call", false, "The model had not called a tool. " + ToolCalls.Said(last.Text));
                        turns.Add(new TurnResult(turn.Role, turn.Content, "", null, [none], 0, Reached: false));
                        all.Add(none with { Check = Named(index, asked.Count, none.Check) });
                        NotReached(index + 1);
                        break;
                    }
                    messages.AddRange(calls.Select(call => new ChatMessage("tool", turn.Content, ToolCallId: call.Id)));
                }
                else
                {
                    // A call left hanging would be refused by most providers, so it is closed off before the user speaks again.
                    if (last.ToolCalls is { Count: > 0 } open) messages.AddRange(open.Select(call => new ChatMessage("tool", "", ToolCallId: call.Id)));
                    messages.Add(new ChatMessage("user", turn.Content));
                }
            }

            var request = new ModelRequest(
                testCase.System ?? suite.System,
                [.. messages],
                testCase.Temperature ?? suite.Temperature,
                testCase.MaxTokens ?? suite.MaxTokens,
                attempt,
                suite.Tools);
            try
            {
                last = await model.CompleteAsync(request, cancellation);
            }
            catch (ModelException exception)
            {
                // One question failing to get through should not lose the answers to all the others.
                return new AttemptResult(last?.Text ?? "", 0, null, null, false, exception.Message, all, null, turns.Count > 0 ? turns : null);
            }
            if (last.InputTokens is not null || last.OutputTokens is not null) counted = true;
            input += last.InputTokens ?? 0;
            output += last.OutputTokens ?? 0;
            cached &= last.FromCache;

            var context = new CheckContext(turn.Content, last, judge);
            var checks = new List<CheckResult>(turn.Checks.Count);
            foreach (var check in turn.Checks)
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
            turns.Add(new TurnResult(turn.Role, turn.Content, last.Text, last.ToolCalls, checks, last.LatencyMs));
            all.AddRange(asked.Count == 1 ? checks : checks.Select(check => check with { Check = Named(index, asked.Count, check.Check) }));
        }

        var answered = turns.Where(turn => turn.Reached).ToArray();
        return new AttemptResult(
            last!.Text, answered.Average(turn => turn.LatencyMs), counted ? (int)input : null, counted ? (int)output : null, cached, null, all,
            asked.Count == 1 ? last.ToolCalls : null,
            asked.Count == 1 ? null : turns);

        void NotReached(int from)
        {
            for (var later = from; later < asked.Count; later++)
            {
                var skipped = asked[later].Checks.Select(check => new CheckResult(check.Description, false, "Not reached: the conversation stopped before this turn.")).ToArray();
                turns.Add(new TurnResult(asked[later].Role, asked[later].Content, "", null, skipped, 0, Reached: false));
                all.AddRange(skipped.Select(check => check with { Check = Named(later, asked.Count, check.Check) }));
            }
        }
    }

    /// <summary>A check as it reads in a list of the whole conversation's checks: <c>turn 2 · contains "8pm"</c>.</summary>
    private static string Named(int index, int turns, string check) => turns == 1 ? check : $"turn {index + 1} · {check}";
}
