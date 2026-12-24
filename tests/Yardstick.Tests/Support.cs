using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Yardstick.Models;
using Yardstick.Suites;

namespace Yardstick.Tests;

internal sealed class TemporaryFolder : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("yardstick-tests-").FullName;

    public string File(string name, string text)
    {
        var path = System.IO.Path.Combine(Path, name);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, text);
        return path;
    }

    public void Dispose() => Directory.Delete(Path, recursive: true);
}

/// <summary>Stands in for a model provider: answers HTTP requests with whatever the test tells it to.</summary>
internal sealed class FakeProvider(Func<FakeProvider.Call, (HttpStatusCode Status, string Body)> respond) : HttpMessageHandler
{
    public sealed record Call(string Path, JsonNode Body, HttpRequestMessage Request)
    {
        /// <summary>The last thing the user said, whichever API shape was used.</summary>
        public string Question => (string?)Body["prompt"] ?? (string)Body["messages"]!.AsArray()[^1]!["content"]!;
    }

    private readonly List<Call> _calls = [];
    private int _inFlight;

    public IReadOnlyList<Call> Calls { get { lock (_calls) return [.. _calls]; } }
    public int MostAtOnce { get; private set; }
    public TimeSpan Delay { get; init; }

    /// <summary>A provider that answers each question by looking it up, in OpenAI's chat format.</summary>
    public static FakeProvider Answering(Func<string, string> answer) => new(call => (HttpStatusCode.OK, Chat(answer(call.Question))));

    public static string Chat(string text) =>
        new JsonObject
        {
            ["choices"] = new JsonArray(new JsonObject { ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = text } }),
            ["usage"] = new JsonObject { ["prompt_tokens"] = 12, ["completion_tokens"] = 5 },
        }.ToJsonString();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
    {
        var call = new Call(request.RequestUri!.AbsolutePath, JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellation))!, request);
        lock (_calls)
        {
            _calls.Add(call);
            MostAtOnce = Math.Max(MostAtOnce, ++_inFlight);
        }
        try
        {
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay, cancellation);
            var (status, body) = respond(call);
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
        finally
        {
            lock (_calls) _inFlight--;
        }
    }
}

internal static class Make
{
    public static readonly ModelTarget Target = new("test", Provider.OpenAi, "http://model.test/v1", "test-model", null, 1.0, 2.0, null);

    public static IModelClient Client(FakeProvider provider, ModelTarget? target = null) => new HttpModelClient(target ?? Target, new HttpClient(provider), apiKey: null);

    public static ModelRequest Request(string question = "Hello", int attempt = 0) => new(null, [new ChatMessage("user", question)], 0, 100, attempt);
}
