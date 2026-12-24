using System.Net;
using Microsoft.Extensions.Time.Testing;
using Yardstick.Models;
using Yardstick.Suites;

namespace Yardstick.Tests;

public sealed class ModelTests
{
    [Fact]
    public async Task AnOpenAiStyleModel_IsAskedAndReadCorrectly()
    {
        var provider = FakeProvider.Answering(_ => "Paris");
        var client = new HttpModelClient(Make.Target, new HttpClient(provider), apiKey: "secret");

        var answer = await client.CompleteAsync(new ModelRequest("Be brief.", [new ChatMessage("user", "Capital of France?")], 0.2, 50, 0), default);

        var call = provider.Calls.Single();
        Assert.Equal("/v1/chat/completions", call.Path);
        Assert.Equal("Bearer secret", call.Request.Headers.Authorization!.ToString());
        Assert.Equal("""{"model":"test-model","temperature":0.2,"messages":[{"role":"system","content":"Be brief."},{"role":"user","content":"Capital of France?"}],"max_tokens":50}""", call.Body.ToJsonString());
        Assert.Equal(("Paris", 12, 5), (answer.Text, answer.InputTokens, answer.OutputTokens));
    }

    [Fact]
    public async Task AnAnthropicModel_IsAskedAndReadCorrectly()
    {
        var provider = new FakeProvider(_ => (HttpStatusCode.OK, """{ "content": [{ "type": "text", "text": "Paris" }], "usage": { "input_tokens": 9, "output_tokens": 2 } }"""));
        var target = Make.Target with { Provider = Provider.Anthropic, Url = "https://api.anthropic.com/v1" };

        var answer = await new HttpModelClient(target, new HttpClient(provider), "secret").CompleteAsync(new ModelRequest("Be brief.", [new ChatMessage("user", "Capital?")], null, null, 0), default);

        var call = provider.Calls.Single();
        Assert.Equal("/v1/messages", call.Path);
        Assert.Equal("secret", call.Request.Headers.GetValues("x-api-key").Single());
        Assert.Equal("""{"model":"test-model","max_tokens":1024,"system":"Be brief.","messages":[{"role":"user","content":"Capital?"}]}""", call.Body.ToJsonString());
        Assert.Equal(("Paris", 9, 2), (answer.Text, answer.InputTokens, answer.OutputTokens));
    }

    [Fact]
    public async Task ATextCompletionModel_GetsTheConversationAsPlainText()
    {
        var provider = new FakeProvider(_ => (HttpStatusCode.OK, """{ "choices": [{ "text": " thou art" }] }"""));
        var target = Make.Target with { Provider = Provider.OpenAiCompletions };

        var answer = await Make.Client(provider, target).CompleteAsync(new ModelRequest("A play.", [new ChatMessage("user", "ROMEO:")], null, 20, 0), default);

        Assert.Equal("/v1/completions", provider.Calls.Single().Path);
        Assert.Equal("A play.\nROMEO:", (string)provider.Calls.Single().Body["prompt"]!);
        Assert.Equal((" thou art", null), (answer.Text, answer.InputTokens));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, """{ "error": { "message": "Slow down" } }""", true, "test answered 429: Slow down")]
    [InlineData(HttpStatusCode.InternalServerError, "", true, "test answered 500: no details given")]
    [InlineData(HttpStatusCode.Unauthorized, """{ "error": { "message": "Bad key" } }""", false, "test answered 401: Bad key")]
    [InlineData(HttpStatusCode.BadRequest, """{ "error": "No such model" }""", false, "test answered 400: No such model")]
    [InlineData(HttpStatusCode.OK, """{ "unexpected": true }""", false, "not a OpenAi reply")]
    public async Task AProviderThatSaysNo_IsReportedClearly_AndOnlyRetriedWhenItCouldHelp(HttpStatusCode status, string body, bool retryable, string message)
    {
        var client = Make.Client(new FakeProvider(_ => (status, body)));

        var error = await Assert.ThrowsAsync<ModelException>(() => client.CompleteAsync(Make.Request(), default));

        Assert.Contains(message, error.Message);
        Assert.Equal(retryable, error.Retryable);
    }

    [Fact]
    public async Task ABriefOutage_IsRetried_WaitingAsLongAsTheProviderAsked()
    {
        var failures = 3;
        var provider = new FakeProvider(_ => failures-- > 0 ? (HttpStatusCode.TooManyRequests, "{}") : (HttpStatusCode.OK, FakeProvider.Chat("Got there")));
        var waits = new List<TimeSpan>();
        var client = new RetryingClient(new FlakyOnce(Make.Client(provider), retryAfter: TimeSpan.FromSeconds(7)), attempts: 4, (wait, _) =>
        {
            waits.Add(wait);
            return Task.CompletedTask;
        });

        var answer = await client.CompleteAsync(Make.Request(), default);

        Assert.Equal("Got there", answer.Text);
        Assert.Equal(TimeSpan.FromSeconds(7), waits[0]);
        // After that, twice as long each time, give or take a quarter.
        Assert.InRange(waits[1].TotalSeconds, 1.5, 2.5);
        Assert.InRange(waits[2].TotalSeconds, 3, 5);
    }

    [Fact]
    public async Task ARefusal_IsNotRetried_AndALongOutageGivesUp()
    {
        var refused = new FakeProvider(_ => (HttpStatusCode.Unauthorized, "{}"));
        var down = new FakeProvider(_ => (HttpStatusCode.ServiceUnavailable, "{}"));
        static Task NoWait(TimeSpan wait, CancellationToken cancellation) => Task.CompletedTask;

        await Assert.ThrowsAsync<ModelException>(() => new RetryingClient(Make.Client(refused), 4, NoWait).CompleteAsync(Make.Request(), default));
        await Assert.ThrowsAsync<ModelException>(() => new RetryingClient(Make.Client(down), 4, NoWait).CompleteAsync(Make.Request(), default));

        Assert.Single(refused.Calls);
        Assert.Equal(4, down.Calls.Count);
    }

    [Fact]
    public async Task TheCache_AnswersARepeatedQuestionWithoutAskingAgain()
    {
        using var folder = new TemporaryFolder();
        var provider = FakeProvider.Answering(question => $"Answer to {question}");
        IModelClient Cached(ModelTarget target) => new CachingClient(Make.Client(provider, target), target, folder.Path);

        var first = await Cached(Make.Target).CompleteAsync(Make.Request("One"), default);
        var again = await Cached(Make.Target).CompleteAsync(Make.Request("One"), default);
        await Cached(Make.Target).CompleteAsync(Make.Request("Two"), default);                                  // another question
        await Cached(Make.Target).CompleteAsync(Make.Request("One", attempt: 1), default);                      // a second try at the same one
        await Cached(Make.Target with { Model = "other-model" }).CompleteAsync(Make.Request("One"), default);   // another model

        Assert.Equal((false, true), (first.FromCache, again.FromCache));
        Assert.Equal(first.Text, again.Text);
        Assert.Equal(4, provider.Calls.Count);

        // A cache file that got damaged is asked for again, not trusted.
        foreach (var file in Directory.GetFiles(folder.Path, "*.json", SearchOption.AllDirectories)) File.WriteAllText(file, "{ not json");
        Assert.False((await Cached(Make.Target).CompleteAsync(Make.Request("One"), default)).FromCache);
    }

    [Fact]
    public async Task RequestsArePacedToTheLimitSet()
    {
        var time = new FakeTimeProvider();
        var waits = new List<TimeSpan>();
        var client = new PacedClient(Make.Client(FakeProvider.Answering(_ => "ok")), requestsPerMinute: 60, time, (wait, _) =>
        {
            waits.Add(wait);
            return Task.CompletedTask;
        });

        for (var request = 0; request < 3; request++) await client.CompleteAsync(Make.Request(), default);

        // Three at once, at sixty a minute: now, in one second, in two.
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], waits);
    }

    [Theory]
    [InlineData("models:\n  a:\n    provider: gemini\n    model: x", "provider is 'gemini'")]
    [InlineData("models:\n  a:\n    url: localhost:8000\n    model: x", "should be a web address")]
    [InlineData("models:\n  a:\n    url: http://x", "needs a 'model:'")]
    [InlineData("models:\n  a:\n    model: x\n    api_key: sk-123", "'api_key' is not something that goes here")]
    [InlineData("models: {}", "lists no models")]
    [InlineData("model: x", "'model' is not something that goes here")]
    public void AMistakeInTheModelsFile_IsExplained(string yaml, string expected)
    {
        Assert.Contains(expected, Assert.Throws<SuiteException>(() => ModelTargets.Parse(yaml)).Message);
    }

    [Fact]
    public void AModelsFile_IsReadWithSensibleDefaults()
    {
        var targets = ModelTargets.Parse("""
            models:
              gpt:
                model: gpt-4o-mini
                key_env: OPENAI_API_KEY
                price: { input: 0.15, output: 0.60 }
              claude: { provider: anthropic, model: claude-haiku-5-5 }
              local: { url: "http://localhost:11434/v1/", model: llama3.2, requests_per_minute: 30 }
            """);

        Assert.Equal((Provider.OpenAi, "https://api.openai.com/v1", "OPENAI_API_KEY"), (targets["gpt"].Provider, targets["gpt"].Url, targets["gpt"].KeyVariable));
        Assert.Equal(0.75, targets["gpt"].Cost(1_000_000, 1_000_000)!.Value, 6);
        Assert.Equal((Provider.Anthropic, "https://api.anthropic.com/v1"), (targets["claude"].Provider, targets["claude"].Url));
        Assert.Equal(("http://localhost:11434/v1", 30), (targets["local"].Url, targets["local"].RequestsPerMinute));
        Assert.Null(targets["local"].Cost(1000, 1000));
    }

    /// <summary>Adds a "wait this long" to the first failure, as a provider's Retry-After header would.</summary>
    private sealed class FlakyOnce(IModelClient inner, TimeSpan retryAfter) : IModelClient
    {
        private bool _first = true;

        public async Task<ModelAnswer> CompleteAsync(ModelRequest request, CancellationToken cancellation)
        {
            try
            {
                return await inner.CompleteAsync(request, cancellation);
            }
            catch (ModelException exception) when (_first)
            {
                _first = false;
                throw new ModelException(exception.Message, exception.Status, exception.Retryable, retryAfter);
            }
        }
    }
}
