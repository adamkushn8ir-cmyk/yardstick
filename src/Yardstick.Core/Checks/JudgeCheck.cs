using Yardstick.Models;
using Yardstick.Suites;

namespace Yardstick.Checks;

/// <summary>
/// Asks a second model whether the answer meets a description. For qualities no pattern can catch,
/// such as tone. It costs a model call, and the judge can be wrong, so plain checks come first.
/// </summary>
public sealed class JudgeCheck(string criteria) : ICheck
{
    private const string Instructions =
        "You are grading an answer against a requirement. Reply with PASS or FAIL on the first line, then one short sentence saying why. Judge only the requirement given.";

    public string Description => $"judge: {criteria}";

    public async ValueTask<CheckOutcome> EvaluateAsync(CheckContext context, CancellationToken cancellation)
    {
        if (context.Judge is null)
            throw new SuiteException("A case uses 'judge', but no judge model is set. Add judge_model to the suite, or pass --judge.");

        var request = new ModelRequest(
            Instructions,
            [new ChatMessage("user", $"Question:\n{context.Question}\n\nAnswer:\n{context.Answer.Text}\n\nRequirement:\n{criteria}")],
            Temperature: 0,
            MaxTokens: 100,
            Attempt: 0);
        var verdict = (await context.Judge.CompleteAsync(request, cancellation)).Text.Trim();

        var firstWord = verdict.Split([' ', '\n', '.', ':', ','], 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim('*', '"').ToUpperInvariant();
        var reason = verdict.Contains('\n') ? verdict[(verdict.IndexOf('\n') + 1)..].Trim() : "";
        return firstWord switch
        {
            "PASS" => CheckOutcome.Pass,
            "FAIL" => CheckOutcome.Fail(reason.Length > 0 ? $"Judge: {reason}" : "The judge failed it."),
            _ => CheckOutcome.Fail($"The judge gave no verdict: \"{EqualsCheck.Shorten(verdict)}\"."),
        };
    }
}
