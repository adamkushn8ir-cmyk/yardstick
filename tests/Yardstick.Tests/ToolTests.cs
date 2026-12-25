using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yardstick.Checks;
using Yardstick.Cli;
using Yardstick.Models;
using Yardstick.Reporting;
using Yardstick.Running;
using Yardstick.Suites;

namespace Yardstick.Tests;

/// <summary>Tools, conversations, and several models side by side.</summary>
public sealed class ToolTests
{
    private const string Desk = """
        name: Desk
        system: You are the front desk.
        tools:
          - name: book_court
            description: Book a court.
            parameters:
              name: string
              court: { type: integer, description: "1 to 6" }
              surface: { type: string, one_of: [hard, clay], optional: true }
          - name: cancel_booking
            parameters: { reference: string }
        cases:
          - id: book
            prompt: Book court 5 for Priya.
            checks:
              - calls: book_court
                with: { name: Priya, court: 5 }
          - id: fact
            prompt: When do you close?
            checks:
              - calls_nothing: true
              - contains: 8pm
          - id: book-then-cancel
            turns:
              - user: Book court 4 for Alex.
                checks:
                  - calls: book_court
                    with: { court: 4 }
              - tool: '{"ok": true, "reference": "R-3310"}'
                checks:
                  - contains: R-3310
                  - calls_nothing: true
              - user: Cancel that.
                checks:
                  - calls: cancel_booking
                    with: { reference: R-3310 }
        """;

    private static string Calling(string tool, string arguments, string id = "call_1") =>
        new JsonObject
        {
            ["choices"] = new JsonArray(new JsonObject
            {
                ["message"] = new JsonObject
                {
                    ["role"] = "assistant",
                    ["content"] = null,
                    ["tool_calls"] = new JsonArray(new JsonObject { ["id"] = id, ["type"] = "function", ["function"] = new JsonObject { ["name"] = tool, ["arguments"] = arguments } }),
                },
            }),
            ["usage"] = new JsonObject { ["prompt_tokens"] = 30, ["completion_tokens"] = 10 },
        }.ToJsonString();

    /// <summary>A model that does everything the Desk suite hopes for.</summary>
    private static FakeProvider GoodDesk() => new(call => (HttpStatusCode.OK, call.Question switch
    {
        "Book court 5 for Priya." => Calling("book_court", """{"name": "Priya", "court": 5}"""),
        "When do you close?" => FakeProvider.Chat("We close at 8pm."),
        "Book court 4 for Alex." => Calling("book_court", """{"name": "Alex", "court": 4}""", "call_book"),
        """{"ok": true, "reference": "R-3310"}""" => FakeProvider.Chat("Booked. Your reference is R-3310."),
        "Cancel that." => Calling("cancel_booking", """{"reference": "R-3310"}"""),
        _ => FakeProvider.Chat("?"),
    }));

    private static Task<RunResult> Run(FakeProvider provider, string suite = Desk) =>
        new Runner(Make.Client(provider)).RunAsync(SuiteLoader.Parse(suite), Make.Target, new RunOptions { Concurrency = 1 });

    [Fact]
    public void TheExampleSuitesInTheRepository_AreRead()
    {
        // Found by walking up from where the tests run, so a mistake in an example is caught before a reader finds it.
        var root = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(root, "examples"))) root = Path.GetDirectoryName(root) ?? throw new DirectoryNotFoundException("examples");

        var desk = SuiteLoader.LoadFile(Path.Combine(root, "examples", "booking-desk.yaml"));
        var front = SuiteLoader.LoadFile(Path.Combine(root, "examples", "front-desk.yaml"));
        var models = ModelTargets.LoadFile(Path.Combine(root, "examples", "yardstick.yaml"));

        Assert.Equal((14, 3, 4), (desk.Cases.Count, desk.Tools!.Count, desk.Cases.Count(testCase => testCase.IsConversation)));
        Assert.Equal(29, front.Cases.Count);
        Assert.Null(front.Tools);
        Assert.Equal(["qwen-3b", "qwen-1.5b", "qwen-0.5b", "shakespeare"], models.Keys);
    }

    [Fact]
    public void ASuitesTools_AreRead_WithTheShortAndTheLongWayOfWritingAParameter()
    {
        var suite = SuiteLoader.Parse(Desk);

        var book = suite.Tools![0];
        Assert.Equal(("book_court", "Book a court."), (book.Name, book.Description));
        Assert.Equal(
            [("name", "string", true), ("court", "integer", true), ("surface", "string", false)],
            book.Parameters.Select(parameter => (parameter.Name, parameter.Type, parameter.Required)));
        Assert.Equal(["hard", "clay"], book.Parameters[2].OneOf);
        Assert.Equal("1 to 6", book.Parameters[1].Description);
        // A conversation keeps its first turn where a one-question case keeps its prompt, and the rest after it.
        var conversation = suite.Cases[2];
        Assert.True(conversation.IsConversation);
        Assert.Equal("Book court 4 for Alex.", conversation.Prompt);
        Assert.Equal([("tool", 2), ("user", 1)], conversation.Later!.Select(turn => (turn.Role, turn.Checks.Count)));
        Assert.Equal("calls book_court with name = Priya, court = 5", suite.Cases[0].Checks[0].Description);
    }

    [Theory]
    [InlineData("checks: [{ calls: book_cort }]", "there is no tool called 'book_cort'. The tools are: book_court, cancel_booking.")]
    [InlineData("checks:\n      - calls: book_court\n        with: { courts: 5 }", "book_court takes no 'courts'. It takes: name, court, surface.")]
    [InlineData("checks: [{ calls_nothing: false }]", "write 'calls_nothing: true'")]
    [InlineData("turns:\n      - tool: '{}'\n        checks: [{ contains: a }]", "the first turn is what the user says")]
    [InlineData("turns:\n      - user: Hi\n      - user: Bye", "has no checks, so it could never fail")]
    [InlineData("turns:\n      - user: Hi\n        tool: '{}'\n        checks: [{ contains: a }]", "a turn is either 'user:'")]
    [InlineData("prompt: Hi\n    turns:\n      - user: Hi\n        checks: [{ contains: a }]", "has both turns and prompt")]
    public void AMistakeWithToolsOrTurns_IsSaidInTermsOfTheFile(string body, string expected)
    {
        var yaml = $"tools:\n  - name: book_court\n    parameters: {{ name: string, court: integer, surface: string }}\n  - name: cancel_booking\ncases:\n  - id: a\n    {(body.StartsWith("checks") ? "prompt: Hi\n    " : "")}{body}\n";

        var error = Assert.Throws<SuiteException>(() => SuiteLoader.Parse(yaml));

        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public void AToolCheck_NeedsTheSuiteToHaveTools_AndAToolNeedsAPlainName()
    {
        Assert.Contains("'calls' needs the suite to list its tools", Assert.Throws<SuiteException>(() => SuiteLoader.Parse("cases:\n  - prompt: Hi\n    checks: [{ calls: x }]")).Message);
        Assert.Contains("A tool's name is letters, digits, _ and -", Assert.Throws<SuiteException>(() => SuiteLoader.Parse("tools:\n  - name: book a court\ncases:\n  - prompt: Hi\n    checks: [{ contains: a }]")).Message);
        Assert.Contains("is 'whole'. A parameter is one of: string, number, integer, boolean.", Assert.Throws<SuiteException>(() => SuiteLoader.Parse("tools:\n  - name: a\n    parameters: { court: whole }\ncases:\n  - prompt: Hi\n    checks: [{ contains: a }]")).Message);
    }

    [Theory]
    [InlineData("""{"name": "Priya", "court": 5}""", null)]
    [InlineData("""{"court": 5, "name": "priya ", "surface": "clay"}""", null)]
    // The number 5 was asked for. The text "5" would break the code that reads it.
    [InlineData("""{"name": "Priya", "court": "5"}""", "\"court\" was \"5\".")]
    [InlineData("""{"name": "Priya"}""", "It left out \"court\". It passed {\"name\": \"Priya\"}")]
    [InlineData("""{"name": "Priya", "court": 5""", "What it passed is not valid JSON: {\"name\": \"Priya\", \"court\": 5")]
    public async Task ACallCheck_HoldsTheCallToItsNameAndWhatItPasses(string arguments, string? problem)
    {
        var check = SuiteLoader.Parse(Desk).Cases[0].Checks[0];

        var outcome = await check.EvaluateAsync(new CheckContext("q", new ModelAnswer("", 1, 1, 1, ToolCalls: [new ToolCall("c", "book_court", arguments)]), null), default);

        Assert.Equal(problem, outcome.Detail);
        Assert.Equal(problem is null, outcome.Passed);
    }

    [Fact]
    public async Task ACallCheck_SaysWhatTheModelDidInstead()
    {
        var suite = SuiteLoader.Parse(Desk);
        var (calls, nothing) = (suite.Cases[0].Checks[0], suite.Cases[1].Checks[0]);
        ValueTask<CheckOutcome> On(ICheck check, string text, params ToolCall[] made) => check.EvaluateAsync(new CheckContext("q", new ModelAnswer(text, 1, 1, 1, ToolCalls: made.Length > 0 ? made : null), null), default);

        // Writing the call out as text is not calling it: nothing waiting for the call would ever see it.
        Assert.Equal("It called no tool. It said: {\"name\": \"book_court\", \"arguments\": {\"court\": 5}}", (await On(calls, "{\"name\": \"book_court\",\n \"arguments\": {\"court\": 5}}")).Detail);
        Assert.Equal("It called no tool. It said nothing either.", (await On(calls, "")).Detail);
        Assert.Equal("It called cancel_booking instead.", (await On(calls, "", new ToolCall("c", "cancel_booking", "{}"))).Detail);
        // Asked twice, the second call being the right one: that passes.
        Assert.True((await On(calls, "", new ToolCall("a", "book_court", """{"name": "Sam", "court": 5}"""), new ToolCall("b", "book_court", """{"name": "Priya", "court": 5}"""))).Passed);
        Assert.True((await On(nothing, "We close at 8pm.")).Passed);
        Assert.Equal("It called cancel_booking({\"reference\": \"R-2291\"}).", (await On(nothing, "", new ToolCall("c", "cancel_booking", """{"reference": "R-2291"}"""))).Detail);
    }

    [Fact]
    public async Task AnOpenAiStyleModel_IsGivenTheToolsAndThePastCalls_AndItsCallsAreRead()
    {
        var provider = new FakeProvider(_ => (HttpStatusCode.OK, Calling("cancel_booking", """{"reference": "R-1"}""", "call_9")));
        var tools = SuiteLoader.Parse(Desk).Tools;
        var messages = new[]
        {
            new ChatMessage("user", "Book court 4."),
            new ChatMessage("assistant", "", [new ToolCall("call_1", "book_court", """{"court": 4}""")]),
            new ChatMessage("tool", """{"ok": true}""", ToolCallId: "call_1"),
            new ChatMessage("user", "Cancel it."),
        };

        var answer = await Make.Client(provider).CompleteAsync(new ModelRequest(null, messages, 0, null, 0, tools), default);

        var body = provider.Calls.Single().Body;
        Assert.Equal("auto", (string)body["tool_choice"]!);
        Assert.Equal(
            """{"type":"function","function":{"name":"book_court","description":"Book a court.","parameters":{"type":"object","properties":{"name":{"type":"string"},"court":{"type":"integer","description":"1 to 6"},"surface":{"type":"string","enum":["hard","clay"]}},"required":["name","court"]}}}""",
            body["tools"]![0]!.ToJsonString());
        Assert.Equal("""{"role":"assistant","content":"","tool_calls":[{"id":"call_1","type":"function","function":{"name":"book_court","arguments":"{\u0022court\u0022: 4}"}}]}""", body["messages"]![1]!.ToJsonString());
        Assert.Equal("""{"role":"tool","content":"{\u0022ok\u0022: true}","tool_call_id":"call_1"}""", body["messages"]![2]!.ToJsonString());
        Assert.Equal("", answer.Text);
        Assert.Equal(new ToolCall("call_9", "cancel_booking", """{"reference": "R-1"}"""), answer.ToolCalls!.Single());
    }

    [Fact]
    public async Task ArgumentsSentAsJsonRatherThanText_AreReadToo_AndAPlainAnswerHasNoCalls()
    {
        var asObject = new FakeProvider(_ => (HttpStatusCode.OK, """{"choices":[{"message":{"content":"On it.","tool_calls":[{"function":{"name":"book_court","arguments":{"court":4}}}]}}]}"""));
        var plain = FakeProvider.Answering(_ => "We close at 8pm.");
        var request = new ModelRequest(null, [new ChatMessage("user", "Hi")], 0, null, 0, SuiteLoader.Parse(Desk).Tools);

        var called = await Make.Client(asObject).CompleteAsync(request, default);
        var said = await Make.Client(plain).CompleteAsync(request, default);

        Assert.Equal(("On it.", new ToolCall("call_0", "book_court", """{"court":4}""")), (called.Text, called.ToolCalls!.Single()));
        Assert.Null(said.ToolCalls);
    }

    [Fact]
    public async Task AnAnthropicModel_IsGivenToolsItsOwnWay_AndItsCallsAreRead()
    {
        var provider = new FakeProvider(_ => (HttpStatusCode.OK, """{ "content": [{ "type": "text", "text": "Cancelling." }, { "type": "tool_use", "id": "toolu_9", "name": "cancel_booking", "input": { "reference": "R-1" } }], "usage": { "input_tokens": 9, "output_tokens": 2 } }"""));
        var target = Make.Target with { Provider = Provider.Anthropic, Url = "https://api.anthropic.com/v1" };
        var messages = new[]
        {
            new ChatMessage("user", "Book courts 3 and 4."),
            new ChatMessage("assistant", "Booking both.", [new ToolCall("toolu_1", "book_court", """{"court": 3}"""), new ToolCall("toolu_2", "book_court", """{"court": 4}""")]),
            new ChatMessage("tool", "ok 3", ToolCallId: "toolu_1"),
            new ChatMessage("tool", "ok 4", ToolCallId: "toolu_2"),
            new ChatMessage("user", "Cancel the second."),
        };

        var answer = await new HttpModelClient(target, new HttpClient(provider), "secret").CompleteAsync(new ModelRequest(null, messages, null, null, 0, SuiteLoader.Parse(Desk).Tools), default);

        var body = provider.Calls.Single().Body;
        Assert.Equal("""{"name":"cancel_booking","description":"","input_schema":{"type":"object","properties":{"reference":{"type":"string"}},"required":["reference"]}}""", body["tools"]![1]!.ToJsonString());
        Assert.Equal("""{"role":"assistant","content":[{"type":"text","text":"Booking both."},{"type":"tool_use","id":"toolu_1","name":"book_court","input":{"court":3}},{"type":"tool_use","id":"toolu_2","name":"book_court","input":{"court":4}}]}""", body["messages"]![1]!.ToJsonString());
        // Both results go back together, in one message from the user, as Anthropic's API requires.
        Assert.Equal("""{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_1","content":"ok 3"},{"type":"tool_result","tool_use_id":"toolu_2","content":"ok 4"}]}""", body["messages"]![2]!.ToJsonString());
        Assert.Equal(4, body["messages"]!.AsArray().Count);
        Assert.Equal(("Cancelling.", new ToolCall("toolu_9", "cancel_booking", """{"reference":"R-1"}""")), (answer.Text, answer.ToolCalls!.Single()));
    }

    [Fact]
    public async Task AModelThatOnlyContinuesText_CannotBeGivenTools_AndAPlainQuestionIsFiledInTheCacheAsBefore()
    {
        var target = Make.Target with { Provider = Provider.OpenAiCompletions };
        var plain = new ModelRequest("Be brief.", [new ChatMessage("user", "Hi")], 0, 50, 0);

        var error = await Assert.ThrowsAsync<ModelException>(() => Make.Client(FakeProvider.Answering(_ => "x"), target).CompleteAsync(plain with { Tools = SuiteLoader.Parse(Desk).Tools }, default));

        Assert.Contains("only continues text, so it cannot be given tools", error.Message);
        Assert.False(error.Retryable);
        // The cache files a question under this text. Tools and calls are left out when there are none, so answers kept before tools existed are still found.
        Assert.Equal("""{"system":"Be brief.","messages":[{"role":"user","content":"Hi"}],"temperature":0,"maxTokens":50,"attempt":0}""", JsonSerializer.Serialize(plain, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    [Fact]
    public async Task AConversation_FollowsOnFromWhatTheModelItselfSaid_AndEveryTurnIsChecked()
    {
        var provider = GoodDesk();

        var run = await Run(provider);

        Assert.All(run.Cases, result => Assert.Equal(CaseStatus.Passed, result.Status));
        var conversation = run.Cases[2].Attempts[0];
        Assert.Equal(
            ["turn 1 · calls book_court with court = 4", "turn 2 · contains \"R-3310\"", "turn 2 · calls no tool", "turn 3 · calls cancel_booking with reference = R-3310"],
            conversation.Checks.Select(check => check.Check));
        Assert.Equal([("user", "", 1), ("tool", "Booked. Your reference is R-3310.", 0), ("user", "", 1)], conversation.Turns!.Select(turn => (turn.Role, turn.Answer, turn.Calls?.Count ?? 0)));
        // The last request carried the whole conversation: the model's own call, the tool's answer under that call's id, what the model said, then the user.
        var last = provider.Calls.Last(call => call.Question == "Cancel that.").Body["messages"]!.AsArray();
        Assert.Equal(["system", "user", "assistant", "tool", "assistant", "user"], last.Select(message => (string)message!["role"]!));
        Assert.Equal("book_court", (string)last[2]!["tool_calls"]![0]!["function"]!["name"]!);
        Assert.Equal("call_book", (string)last[3]!["tool_call_id"]!);
        Assert.Equal("Booked. Your reference is R-3310.", (string)last[4]!["content"]!);
        // Every request carried the tools, the one-question cases included.
        Assert.All(provider.Calls, call => Assert.Equal(2, call.Body["tools"]!.AsArray().Count));
        // A one-question case keeps its calls beside its answer, and has no turns.
        Assert.Equal("book_court", run.Cases[0].Attempts[0].Calls!.Single().Name);
        Assert.Null(run.Cases[0].Attempts[0].Turns);
        // Five answers in all: three calls (30 and 10 tokens each) and two in words (12 and 5).
        Assert.Equal((5, 3 * 30 + 2 * 12, 3 * 10 + 2 * 5), (provider.Calls.Count, run.Summary.InputTokens, run.Summary.OutputTokens));
    }

    [Fact]
    public async Task AToolsResultWithNoCallToAnswer_StopsTheConversation_AndTheRestIsMarkedNotReached()
    {
        // This model talks about booking and never calls the tool.
        var provider = FakeProvider.Answering(_ => "I've booked court 4 for Alex.");

        var run = await Run(provider);

        var conversation = run.Cases[2];
        Assert.Equal(CaseStatus.Failed, conversation.Status);
        Assert.Equal(
            [
                ("turn 1 · calls book_court with court = 4", "It called no tool. It said: I've booked court 4 for Alex."),
                ("turn 2 · answers the tool call", "The model had not called a tool. It said: I've booked court 4 for Alex."),
                ("turn 3 · calls cancel_booking with reference = R-3310", "Not reached: the conversation stopped before this turn."),
            ],
            conversation.Attempts[0].Checks.Select(check => (check.Check, check.Detail!)));
        Assert.Equal([true, false, false], conversation.Attempts[0].Turns!.Select(turn => turn.Reached));
        // The model was asked once for this case, not three times.
        Assert.Single(provider.Calls, call => call.Question == "Book court 4 for Alex.");
        Assert.DoesNotContain(provider.Calls, call => call.Question == "Cancel that.");
    }

    [Fact]
    public async Task ACallLeftHanging_IsClosedOffBeforeTheUserSpeaksAgain()
    {
        const string suite = """
            tools: [{ name: book_court, parameters: { court: integer } }]
            cases:
              - id: a
                turns:
                  - user: Book court 4.
                    checks: [{ calls: book_court }]
                  - user: Thanks.
                    checks: [{ calls_nothing: true }]
            """;
        var provider = new FakeProvider(call => (HttpStatusCode.OK, call.Question == "Thanks." ? FakeProvider.Chat("You're welcome.") : Calling("book_court", """{"court": 4}""", "call_7")));

        var run = await Run(provider, suite);

        Assert.Equal(CaseStatus.Passed, run.Cases[0].Status);
        var last = provider.Calls[^1].Body["messages"]!.AsArray();
        Assert.Equal(["user", "assistant", "tool", "user"], last.Select(message => (string)message!["role"]!));
        Assert.Equal(("call_7", ""), ((string)last[2]!["tool_call_id"]!, (string)last[2]!["content"]!));
    }

    [Fact]
    public async Task AModelThatCannotBeReachedMidConversation_FailsTheCaseAndKeepsWhatWasSaidSoFar()
    {
        var provider = new FakeProvider(call => call.Question.StartsWith('{') ? (HttpStatusCode.BadRequest, """{"error": "tool messages are not supported"}""") : (HttpStatusCode.OK, Calling("book_court", """{"name": "Alex", "court": 4}""")));

        var run = await Run(provider);

        var attempt = run.Cases[2].Attempts[0];
        Assert.Equal("test answered 400: tool messages are not supported", attempt.Error);
        Assert.False(attempt.Passed);
        Assert.Single(attempt.Turns!);
        Assert.True(attempt.Checks.Single().Passed);
    }

    [Fact]
    public async Task TheReport_ShowsAConversationTurnByTurn_WithTheCallsTheModelMade()
    {
        var run = await Run(GoodDesk());

        var html = HtmlReport.Render(run);

        Assert.Contains("""book_court({\u0022name\u0022: \u0022Alex\u0022, \u0022court\u0022: 4})""", html);
        Assert.Contains("""{"role":"tool","said":"{\u0022ok\u0022: true, \u0022reference\u0022: \u0022R-3310\u0022}","answer":"Booked. Your reference is R-3310.","checks":[""", html);
        Assert.Contains("\"reached\":true", html);
    }

    [Fact]
    public async Task Matrix_AsksEveryModelTheSameQuestions_AndLaysTheResultsSideBySide()
    {
        using var folder = new TemporaryFolder();
        folder.File("yardstick.yaml", """
            models:
              big: { url: "http://big.test/v1", model: big-1 }
              small: { url: "http://small.test/v1", model: small-1 }
              tiny: { url: "http://tiny.test/v1", model: tiny-1 }
            """);
        folder.File("suite.yaml", """
            name: Club
            cases:
              - id: capital
                prompt: Capital of France?
                checks: [{ contains: Paris }]
              - id: sum
                prompt: 17 + 26?
                checks: [{ number: 43 }]
            """);
        // "big" gets both right, "small" gets the sum wrong, "tiny" gets both wrong.
        var provider = new FakeProvider(call => (HttpStatusCode.OK, FakeProvider.Chat((call.Request.RequestUri!.Host, call.Question.StartsWith("Capital")) switch
        {
            ("tiny.test", _) => "No idea.",
            (_, true) => "Paris.",
            ("big.test", false) => "43",
            _ => "42",
        })));
        var output = new StringWriter();
        var app = new App(output, output, folder.Path, provider);

        var code = await app.RunAsync(["matrix", "suite.yaml", "--models", "big,small,tiny", "--report", "grid.html"]);

        var text = output.ToString().ReplaceLineEndings("\n");
        Assert.Equal(0, code);
        Assert.Contains("  big  2 of 2 pass", text);
        // The grid: a row for each question, a column for each model, in the order they were named.
        var grid = text.Split('\n').Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToArray();
        Assert.Contains(grid, row => row.SequenceEqual(["big", "small", "tiny"]));
        Assert.Contains(grid, row => row.SequenceEqual(["capital", "✓", "✓", "✗"]));
        Assert.Contains(grid, row => row.SequenceEqual(["sum", "✓", "✗", "✗"]));
        Assert.Contains(grid, row => row.SequenceEqual(["pass", "2", "of", "2", "1", "of", "2", "0", "of", "2"]));
        // The marks sit under the names.
        var lines = text.Split('\n');
        var header = lines.Single(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries).SequenceEqual(["big", "small", "tiny"]));
        Assert.Equal(header.IndexOf("small", StringComparison.Ordinal) + 2, lines.Single(line => line.StartsWith("sum")).IndexOf('✗'));
        Assert.Equal(3, Directory.GetFiles(Path.Combine(folder.Path, "runs")).Length);
        var html = File.ReadAllText(Path.Combine(folder.Path, "grid.html"));
        Assert.Contains("\"sameTest\":true", html);
        Assert.Contains("""{"id":"sum","prompt":"17 \u002B 26?","cells":[{"status":"passed",""", html);

        // The same grid from the runs it saved, with no model asked again.
        var asked = provider.Calls.Count;
        output.GetStringBuilder().Clear();
        var runs = Directory.GetFiles(Path.Combine(folder.Path, "runs")).Order().ToArray();
        Assert.Equal(0, await app.RunAsync(["matrix", .. runs]));
        Assert.Contains("pass", output.ToString());
        Assert.Equal(asked, provider.Calls.Count);

        output.GetStringBuilder().Clear();
        Assert.Equal(2, await app.RunAsync(["matrix", "suite.yaml", "--models", "big"]));
        Assert.Contains("A grid needs at least two models", output.ToString());
        Assert.Equal(2, await app.RunAsync(["matrix", runs[0]]));
        Assert.Equal(2, await app.RunAsync(["matrix", "suite.yaml", "--models", "big,huge"]));
        Assert.Contains("There is no model called 'huge'", output.ToString());
    }
}
