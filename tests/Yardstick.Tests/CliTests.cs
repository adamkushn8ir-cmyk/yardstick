using System.Net;
using Yardstick.Cli;

namespace Yardstick.Tests;

public sealed class CliTests : IDisposable
{
    private readonly TemporaryFolder _folder = new();
    private readonly StringWriter _output = new();
    private readonly StringWriter _errors = new();

    public CliTests()
    {
        _folder.File("yardstick.yaml", """
            models:
              small: { url: "http://small.test/v1", model: small-1 }
              big: { url: "http://big.test/v1", model: big-1, price: { input: 1, output: 2 } }
              locked: { url: "http://locked.test/v1", model: x, key_env: YARDSTICK_TEST_KEY_THAT_IS_NOT_SET }
            """);
        _folder.File("suite.yaml", """
            name: Club
            cases:
              - id: capital
                prompt: Capital of France?
                checks: [{ contains: Paris }]
              - id: sum
                prompt: 17 + 26?
                checks: [{ number: 43 }]
            """);
    }

    public void Dispose() => _folder.Dispose();

    /// <summary>"big" gets both right. "small" gets the sum wrong.</summary>
    private static FakeProvider Models() => new(call => (HttpStatusCode.OK, FakeProvider.Chat(call.Question.StartsWith("Capital") ? "Paris." : call.Request.RequestUri!.Host == "big.test" ? "43" : "42")));

    private async Task<(int Code, string Output, FakeProvider Provider)> Yardstick(FakeProvider? provider, params string[] args)
    {
        provider ??= Models();
        _output.GetStringBuilder().Clear();
        var code = await new App(_output, _errors, _folder.Path, provider).RunAsync(args);
        return (code, _output.ToString() + _errors, provider);
    }

    [Fact]
    public async Task Run_PrintsEachResult_SavesTheRun_AndFailsTheBuildWhenAnAnswerIsWrong()
    {
        var (bigCode, big, _) = await Yardstick(null, "run", "suite.yaml", "--model", "big", "--out", "big.json");
        var (smallCode, small, _) = await Yardstick(null, "run", "suite.yaml", "--model", "small", "--out", "small.json");

        Assert.Equal(0, bigCode);
        Assert.Contains("✓ capital", big);
        Assert.Contains("2 of 2 pass", big);
        Assert.Contains("$0.000044", big);
        Assert.Equal(1, smallCode);
        Assert.Contains("✗ sum\n      number is 43 — Its final number is 42.", small.ReplaceLineEndings("\n"));
        Assert.Contains("1 of 2 pass", small);
        Assert.True(File.Exists(Path.Combine(_folder.Path, "small.json")));
    }

    [Fact]
    public async Task RunningAgain_AnswersFromTheCache_UnlessToldNotTo()
    {
        var provider = Models();
        await Yardstick(provider, "run", "suite.yaml", "--model", "big");

        var (_, second, _) = await Yardstick(provider, "run", "suite.yaml", "--model", "big");
        Assert.Equal(2, provider.Calls.Count);
        Assert.Contains("2 of 2 answers from cache", second);

        await Yardstick(provider, "run", "suite.yaml", "--model", "big", "--no-cache");
        Assert.Equal(4, provider.Calls.Count);
    }

    [Fact]
    public async Task Compare_ShowsWhatBroke_AndFailsTheBuildOnlyThen()
    {
        await Yardstick(null, "run", "suite.yaml", "--model", "big", "--out", "big.json");
        await Yardstick(null, "run", "suite.yaml", "--model", "small", "--out", "small.json");

        var (worseCode, worse, _) = await Yardstick(null, "compare", "big.json", "small.json", "--report", "out/report.html");
        var (betterCode, better, _) = await Yardstick(null, "compare", "small.json", "big.json");
        var (sameCode, same, _) = await Yardstick(null, "compare", "big.json", "big.json");

        Assert.Equal(1, worseCode);
        Assert.Contains("big → small: 2 → 1 of 2 pass", worse);
        Assert.Contains("Broke (1)\n  sum\n      number is 43 — Its final number is 42.", worse.ReplaceLineEndings("\n"));
        var report = File.ReadAllText(Path.Combine(_folder.Path, "out", "report.html"));
        Assert.Contains("<!doctype html>", report);
        Assert.Contains("--surface-1:#071d16", report);
        Assert.DoesNotContain("/*! house.css */", report);
        Assert.Equal(0, betterCode);
        Assert.Contains("Fixed (1)\n  sum", better.ReplaceLineEndings("\n"));
        Assert.Equal(0, sameCode);
        Assert.Contains("Nothing broke and nothing was fixed.", same);
    }

    [Fact]
    public async Task RunAgainstAnEarlierRun_PassesAsLongAsNothingThatWorkedHasBroken()
    {
        await Yardstick(null, "run", "suite.yaml", "--model", "small", "--out", "baseline.json");

        // Still one wrong, but it was wrong before too.
        var (unchanged, _, _) = await Yardstick(null, "run", "suite.yaml", "--model", "small", "--compare-to", "baseline.json");
        var everythingWrong = FakeProvider.Answering(_ => "I do not know.");
        var (worse, output, _) = await Yardstick(everythingWrong, "run", "suite.yaml", "--model", "small", "--compare-to", "baseline.json", "--no-cache");

        Assert.Equal(0, unchanged);
        Assert.Equal(1, worse);
        Assert.Contains("Broke (1)\n  capital", output.ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task Init_WritesAStarterThatLoads_AndLeavesExistingFilesAlone()
    {
        File.Delete(Path.Combine(_folder.Path, "yardstick.yaml"));

        var (code, first, _) = await Yardstick(null, "init");
        var (_, second, _) = await Yardstick(null, "init");
        var (runCode, run, _) = await Yardstick(FakeProvider.Answering(question => question.Contains("France") ? "Paris" : question.Contains("17") ? "43" : "{\"name\":\"Sam\",\"court\":3}"), "run", "suites/example.yaml");

        Assert.Equal(0, code);
        Assert.Contains("Wrote yardstick.yaml", first);
        Assert.Contains("Kept yardstick.yaml", second);
        Assert.Equal(0, runCode);
        Assert.Contains("3 of 3 pass", run);
    }

    [Theory]
    [InlineData(new[] { "run", "missing.yaml", "--model", "big" }, "Suite file not found")]
    [InlineData(new[] { "run", "suite.yaml", "--model", "huge" }, "There is no model called 'huge' in yardstick.yaml. It has: small, big, locked.")]
    [InlineData(new[] { "run", "suite.yaml" }, "Say which model to test with --model.")]
    [InlineData(new[] { "run", "suite.yaml", "--model", "locked" }, "reads its API key from YARDSTICK_TEST_KEY_THAT_IS_NOT_SET, which is not set")]
    [InlineData(new[] { "run", "suite.yaml", "--model", "big", "--repeat", "many" }, "--repeat should be a whole number.")]
    [InlineData(new[] { "run", "suite.yaml", "--model" }, "--model needs a value.")]
    [InlineData(new[] { "compare", "a.json" }, "This command needs the later run.")]
    [InlineData(new[] { "frobnicate" }, "There is no 'frobnicate' command.")]
    public async Task AMistakeOnTheCommandLine_GetsAPlainSentence_AndItsOwnExitCode(string[] args, string expected)
    {
        var (code, output, _) = await Yardstick(null, args);

        Assert.Equal(2, code);
        Assert.Contains(expected, output);
        Assert.DoesNotContain("   at ", output);
    }

    [Fact]
    public async Task AModelThatCannotBeReached_FailsTheCases_AndSaysWhy()
    {
        var down = new FakeProvider(_ => (HttpStatusCode.Unauthorized, """{ "error": { "message": "Bad key" } }"""));

        var (code, output, _) = await Yardstick(down, "run", "suite.yaml", "--model", "big");

        Assert.Equal(1, code);
        Assert.Contains("✗ capital\n      big answered 401: Bad key", output.ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task Help_ListsTheCommands_AndChecksListsTheChecks()
    {
        var (_, help, _) = await Yardstick(null);
        var (_, checks, _) = await Yardstick(null, "checks");

        Assert.Contains("run <suite.yaml> --model <name>", help);
        foreach (var kind in Checks.CheckFactory.Kinds.Where(kind => kind is not ("min_words" or "max_chars"))) Assert.Contains($"- {kind}:", checks);
    }
}
