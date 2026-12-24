using Yardstick.Checks;
using Yardstick.Models;
using Yardstick.Suites;

namespace Yardstick.Tests;

public sealed class CheckTests
{
    private static async Task<CheckOutcome> Run(string check, string answer, double latencyMs = 100, IModelClient? judge = null)
    {
        var suite = SuiteLoader.Parse($"cases:\n  - id: a\n    prompt: The question\n    checks:\n      - {check}\n");
        return await suite.Cases[0].Checks[0].EvaluateAsync(new CheckContext("The question", new ModelAnswer(answer, 1, 1, latencyMs), judge), default);
    }

    [Theory]
    // contains
    [InlineData("contains: 9am", "We open at 9AM on Sundays.", true)]
    [InlineData("contains: 9am", "We open at nine.", false)]
    [InlineData("contains: [9am, Sunday]", "9am every day", false)]
    [InlineData("contains: Paris\n        case_sensitive: true", "paris", false)]
    [InlineData("contains_any: [yes, correct]", "That is correct.", true)]
    [InlineData("contains_any: [yes, correct]", "No.", false)]
    [InlineData("not_contains: [sorry, cannot]", "Here you go.", true)]
    [InlineData("not_contains: [sorry, cannot]", "Sorry, I can't.", false)]
    // equals forgives the wrapping models add, and nothing else
    [InlineData("equals: Paris", "  **Paris.**  ", true)]
    [InlineData("equals: Paris", "The capital is Paris.", false)]
    [InlineData("regex: '^\\d{4}-\\d{2}-\\d{2}$'", "2026-12-24", true)]
    [InlineData("regex: '^\\d{4}-\\d{2}-\\d{2}$'", "24 December", false)]
    // number reads the last number, because models show their working first
    [InlineData("number: 43", "17 + 26 = 43", true)]
    [InlineData("number: 43", "17 + 26 = 42", false)]
    [InlineData("number: 1250000", "That comes to $1,250,000.", true)]
    [InlineData("number: 3.14\n        tolerance: 0.01", "About 3.1416", true)]
    [InlineData("number: 3.14\n        tolerance: 0.01", "About 3.2", false)]
    [InlineData("number: -5", "The answer is -5.", true)]
    [InlineData("number: 43", "Forty-three", false)]
    // json finds the JSON wherever the model put it
    [InlineData("json: { name: Sam, court: 3 }", "Sure!\n```json\n{ \"name\": \"sam\", \"court\": 3, \"time\": \"6pm\" }\n```\nAnything else?", true)]
    // 3 means the number; "3" in quotes means the text
    [InlineData("json: { court: 3 }", "{ \"court\": \"3\" }", false)]
    [InlineData("json: { court: \"3\" }", "{ \"court\": \"3\" }", true)]
    [InlineData("json: { court: \"3\" }", "{ \"court\": 3 }", false)]
    [InlineData("json: { paid: true, note: null }", "{ \"paid\": true, \"note\": null }", true)]
    [InlineData("json: { paid: true }", "{ \"paid\": \"true\" }", false)]
    [InlineData("json: { court: 3 }", "{ \"court\": 4 }", false)]
    [InlineData("json: { court: 3 }", "{ \"name\": \"Sam\" }", false)]
    [InlineData("json: { items.1.id: b, ok: true }", "{ \"ok\": true, \"items\": [{ \"id\": \"a\" }, { \"id\": \"b\" }] }", true)]
    [InlineData("json: { tags: [a, b] }", "{ \"tags\": [\"a\", \"b\"] }", true)]
    [InlineData("json: { tags: [a, b] }", "{ \"tags\": [\"a\"] }", false)]
    [InlineData("json: true", "[1, 2, 3]", true)]
    [InlineData("json: true", "{ name: Sam }", false)]
    [InlineData("json: true", "No JSON here.", false)]
    // length
    [InlineData("max_words: 5", "One two three four five", true)]
    [InlineData("max_words: 5", "One two three four five six", false)]
    [InlineData("min_words: 3", "Too short", false)]
    [InlineData("max_chars: 10", "0123456789", true)]
    [InlineData("max_chars: 10", "0123456789!", false)]
    // similarity
    [InlineData("similar_to: The courts open at nine on Sundays\n        at_least: 0.6", "On Sundays the courts open at nine.", true)]
    [InlineData("similar_to: The courts open at nine on Sundays\n        at_least: 0.6", "I am not sure about that.", false)]
    public async Task ACheck_PassesWhatItShould_AndFailsWhatItShould(string check, string answer, bool passes)
    {
        var outcome = await Run(check, answer);

        Assert.Equal(passes, outcome.Passed);
        // A failure always says what was wrong with the answer.
        Assert.Equal(passes, outcome.Detail is null);
    }

    [Fact]
    public async Task AFailure_SaysWhatTheAnswerActuallyDid()
    {
        Assert.Equal("Its final number is 42.", (await Run("number: 43", "17 + 26 = 42")).Detail);
        Assert.Equal("\"court\" is 4.", (await Run("json: { court: 3 }", "{ \"court\": 4 }")).Detail);
        Assert.Equal("\"Sunday\" does not appear.", (await Run("contains: [9am, Sunday]", "9am")).Detail);
        Assert.Equal("It is 6 words.", (await Run("max_words: 5", "a b c d e f")).Detail);
        Assert.Equal("It took 2,500 ms.", (await Run("max_latency_ms: 2000", "fine", latencyMs: 2500)).Detail);
        Assert.True((await Run("max_latency_ms: 2000", "fine", latencyMs: 1500)).Passed);
    }

    [Theory]
    [InlineData("PASS\nIt greets the customer politely.", true, null)]
    [InlineData("FAIL\nIt is curt.", false, "Judge: It is curt.")]
    [InlineData("**Pass** - fine", true, null)]
    [InlineData("I think this is probably acceptable.", false, "The judge gave no verdict: \"I think this is probably acceptable.\".")]
    public async Task TheJudge_IsAskedAboutTheAnswer_AndItsVerdictIsTheResult(string verdict, bool passes, string? detail)
    {
        var provider = FakeProvider.Answering(_ => verdict);

        var outcome = await Run("judge: Is polite", "Good morning! How can I help?", judge: Make.Client(provider));

        Assert.Equal((passes, detail), (outcome.Passed, outcome.Detail));
        var sent = provider.Calls.Single().Question;
        Assert.Contains("The question", sent);
        Assert.Contains("Good morning! How can I help?", sent);
        Assert.Contains("Is polite", sent);
    }

    [Fact]
    public async Task AJudgeCheckWithNoJudgeModel_SaysHowToSetOne()
    {
        var error = await Assert.ThrowsAsync<SuiteException>(() => Run("judge: Is polite", "Hello"));

        Assert.Contains("judge_model", error.Message);
    }
}
