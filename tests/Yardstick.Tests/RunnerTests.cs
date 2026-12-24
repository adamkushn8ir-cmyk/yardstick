using System.Net;
using Yardstick.Comparing;
using Yardstick.Reporting;
using Yardstick.Running;
using Yardstick.Suites;

namespace Yardstick.Tests;

public sealed class RunnerTests
{
    private const string Sums = """
        name: Sums
        system: Just the number.
        defaults: { temperature: 0, max_tokens: 20 }
        cases:
          - id: two-plus-two
            prompt: 2 + 2
            tags: [easy]
            checks: [{ number: 4 }]
          - id: seven-times-eight
            prompt: 7 * 8
            tags: [hard]
            checks: [{ number: 56 }]
          - id: ten-minus-three
            prompt: 10 - 3
            tags: [easy]
            checks: [{ number: 7 }, { max_words: 3 }]
        """;

    private static readonly Suite Suite = SuiteLoader.Parse(Sums);

    private static Task<RunResult> Run(FakeProvider provider, RunOptions? options = null, Suite? suite = null) =>
        new Runner(Make.Client(provider)).RunAsync(suite ?? Suite, Make.Target, options ?? new RunOptions());

    private static FakeProvider Calculator(string sevenTimesEight = "56") => FakeProvider.Answering(question => question switch
    {
        "2 + 2" => "4",
        "7 * 8" => sevenTimesEight,
        "10 - 3" => "7",
        _ => "?",
    });

    [Fact]
    public async Task ARun_AsksEveryQuestion_AndMarksEachAnswer()
    {
        var provider = Calculator(sevenTimesEight: "54");

        var run = await Run(provider);

        Assert.Equal([CaseStatus.Passed, CaseStatus.Failed, CaseStatus.Passed], run.Cases.Select(result => result.Status));
        Assert.Equal("Its final number is 54.", run.Cases[1].Attempts[0].Checks[0].Detail);
        Assert.Equal((3, 2, 1, 0), (run.Summary.Cases, run.Summary.Passed, run.Summary.Failed, run.Summary.Flaky));
        Assert.Equal((36, 15), (run.Summary.InputTokens, run.Summary.OutputTokens));
        // The suite's settings went with every question.
        Assert.All(provider.Calls, call => Assert.Equal("Just the number.", (string)call.Body["messages"]![0]!["content"]!));
        Assert.All(provider.Calls, call => Assert.Equal(20, (int)call.Body["max_tokens"]!));
    }

    [Fact]
    public async Task AskingSeveralTimes_ShowsUpAnAnswerThatOnlySometimesPasses()
    {
        var asked = 0;
        var provider = FakeProvider.Answering(question => question == "7 * 8" ? Interlocked.Increment(ref asked) % 2 == 0 ? "56" : "54" : question == "2 + 2" ? "4" : "7");

        var run = await Run(provider, new RunOptions { Repeat = 4, Concurrency = 1 });

        Assert.Equal(12, provider.Calls.Count);
        Assert.Equal(CaseStatus.Flaky, run.Cases[1].Status);
        Assert.Equal(0.5, run.Cases[1].PassRate);
        Assert.Equal(1, run.Summary.Flaky);
    }

    [Fact]
    public async Task OneQuestionThatCannotBeAsked_DoesNotLoseTheOthers()
    {
        var provider = new FakeProvider(call => call.Question == "7 * 8" ? (HttpStatusCode.BadRequest, """{ "error": { "message": "Too long" } }""") : (HttpStatusCode.OK, FakeProvider.Chat(call.Question == "2 + 2" ? "4" : "7")));

        var run = await Run(provider);

        Assert.Equal([CaseStatus.Passed, CaseStatus.Failed, CaseStatus.Passed], run.Cases.Select(result => result.Status));
        Assert.Equal("test answered 400: Too long", run.Cases[1].Attempts[0].Error);
        Assert.Equal(1, run.Summary.Errors);
    }

    [Fact]
    public async Task OnlyTaggedCasesRun_WhenATagIsGiven()
    {
        var run = await Run(Calculator(), new RunOptions { Tags = ["easy"] });

        Assert.Equal(["two-plus-two", "ten-minus-three"], run.Cases.Select(result => result.Id));
        await Assert.ThrowsAsync<SuiteException>(() => Run(Calculator(), new RunOptions { Tags = ["missing"] }));
    }

    [Fact]
    public async Task NoMoreQuestionsAreInFlightAtOnce_ThanAllowed()
    {
        var provider = new FakeProvider(_ => (HttpStatusCode.OK, FakeProvider.Chat("4"))) { Delay = TimeSpan.FromMilliseconds(30) };
        var many = SuiteLoader.Parse("cases:\n" + string.Concat(Enumerable.Range(0, 12).Select(number => $"  - id: c{number}\n    prompt: q{number}\n    checks: [{{ number: 4 }}]\n")));

        await Run(provider, new RunOptions { Concurrency = 3 }, many);

        Assert.Equal(12, provider.Calls.Count);
        Assert.Equal(3, provider.MostAtOnce);
    }

    [Fact]
    public async Task ARun_SavedAndLoaded_IsTheSameRun()
    {
        using var folder = new TemporaryFolder();
        var run = await Run(Calculator(sevenTimesEight: "54"));
        var path = Path.Combine(folder.Path, "runs", "a.json");

        run.Save(path);
        var loaded = RunResult.Load(path);

        Assert.Equal(run.Summary, loaded.Summary);
        Assert.Equal(run.Cases[1].Attempts[0].Checks, loaded.Cases[1].Attempts[0].Checks);
        Assert.Throws<SuiteException>(() => RunResult.Load(folder.File("not-a-run.json", "{ \"hello\": 1 }")));
    }

    [Fact]
    public async Task ComparingTwoRuns_SortsEveryCaseIntoWhatHappenedToIt()
    {
        var before = await Run(FakeProvider.Answering(question => question switch { "2 + 2" => "4", "7 * 8" => "54", _ => "7" }));
        var changed = SuiteLoader.Parse(Sums.Replace("prompt: 10 - 3", "prompt: What is 10 - 3?").Replace("  - id: two-plus-two", "  - id: nine-squared\n    prompt: 9 * 9\n    checks: [{ number: 81 }]\n  - id: two-plus-two"));
        var after = await Run(FakeProvider.Answering(question => question switch { "2 + 2" => "5", "7 * 8" => "56", "9 * 9" => "81", _ => "7" }), suite: changed);

        var comparison = RunComparison.Of(before, after);

        Assert.Equal(
            [("two-plus-two", Change.Broke), ("seven-times-eight", Change.Fixed), ("ten-minus-three", Change.StillPassing), ("nine-squared", Change.Added)],
            comparison.Cases.Select(item => (item.Id, item.Change)));
        Assert.True(comparison.HasRegressions);
        Assert.True(comparison.Cases.Single(item => item.Id == "ten-minus-three").Reworded);
        Assert.False(comparison.Cases.Single(item => item.Id == "two-plus-two").Reworded);
        Assert.Equal(Change.Removed, RunComparison.Of(after, before).Cases.Single(item => item.Id == "nine-squared").Change);
        Assert.False(RunComparison.Of(before, before).HasRegressions);
    }

    [Fact]
    public async Task AFlakyCase_DoesNotCountAsPassing_WhenRunsAreCompared()
    {
        var reliable = await Run(Calculator(), new RunOptions { Repeat = 2 });
        var asked = 0;
        var unreliable = await Run(FakeProvider.Answering(question => question == "7 * 8" ? asked++ == 0 ? "56" : "54" : question == "2 + 2" ? "4" : "7"), new RunOptions { Repeat = 2, Concurrency = 1 });

        Assert.Equal(Change.Broke, RunComparison.Of(reliable, unreliable).Cases.Single(item => item.Id == "seven-times-eight").Change);
    }

    [Fact]
    public async Task TheReport_HoldsTheRun_AndAnAnswerCannotBreakOutOfThePage()
    {
        var hostile = "</script><script>alert('x')</script>";
        var before = await Run(Calculator());
        var after = await Run(Calculator(sevenTimesEight: hostile));

        var page = HtmlReport.Render(after, before);

        // Only the page's own two script blocks end; the answer's "</script>" was written another way.
        Assert.Equal(2, page.Split("</script>").Length - 1);
        Assert.Contains("<title>Sums · Yardstick</title>", page);
        var data = System.Text.Json.JsonDocument.Parse(page.Split("<script id=\"data\" type=\"application/json\">")[1].Split("</script>")[0]).RootElement;
        Assert.Equal("broke", data.GetProperty("cases")[0].GetProperty("change").GetString());
        Assert.Equal(hostile, data.GetProperty("cases")[0].GetProperty("after").GetProperty("attempts")[0].GetProperty("answer").GetString());
        Assert.Equal(3, data.GetProperty("before").GetProperty("summary").GetProperty("passed").GetInt32());
    }
}
