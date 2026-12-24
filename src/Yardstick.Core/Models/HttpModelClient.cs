using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Yardstick.Models;

/// <summary>Talks to a model over HTTP. The three providers differ only in the shape of the request and the reply.</summary>
public sealed class HttpModelClient(ModelTarget target, HttpClient http, string? apiKey) : IModelClient
{
    public async Task<ModelAnswer> CompleteAsync(ModelRequest request, CancellationToken cancellation)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, target.Url + Path());
        message.Content = JsonContent.Create(Body(request));
        if (target.Provider == Provider.Anthropic)
        {
            message.Headers.Add("anthropic-version", "2023-06-01");
            if (apiKey is not null) message.Headers.Add("x-api-key", apiKey);
        }
        else if (apiKey is not null)
        {
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        var clock = Stopwatch.StartNew();
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(message, cancellation);
        }
        catch (HttpRequestException exception)
        {
            throw new ModelException($"Could not reach {target.Url}: {exception.Message}", retryable: true);
        }
        catch (TaskCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new ModelException($"{target.Name} did not answer in time.", retryable: true);
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(cancellation);
            var latency = clock.Elapsed.TotalMilliseconds;
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                // Too many requests, and faults on the provider's side, are worth another try. A bad key or a bad request is not.
                throw new ModelException($"{target.Name} answered {status}: {ErrorMessage(text)}", status, retryable: status is 408 or 409 or 429 or >= 500, response.Headers.RetryAfter?.Delta);
            }

            try
            {
                return Read(JsonNode.Parse(text)!, latency);
            }
            catch (Exception exception) when (exception is JsonException or NullReferenceException or InvalidOperationException or ArgumentOutOfRangeException)
            {
                throw new ModelException($"{target.Name} sent back something that is not a {target.Provider} reply. Check the url and provider in yardstick.yaml.");
            }
        }
    }

    private string Path() => target.Provider switch
    {
        Provider.Anthropic => "/messages",
        Provider.OpenAiCompletions => "/completions",
        _ => "/chat/completions",
    };

    private JsonObject Body(ModelRequest request)
    {
        var body = new JsonObject { ["model"] = target.Model };
        if (request.Temperature is { } temperature) body["temperature"] = temperature;

        switch (target.Provider)
        {
            case Provider.Anthropic:
                body["max_tokens"] = request.MaxTokens ?? 1024;
                if (request.System is not null) body["system"] = request.System;
                body["messages"] = Messages(request, includeSystem: false);
                break;
            case Provider.OpenAiCompletions:
                // A model that only continues text gets the conversation as plain text to carry on from.
                body["prompt"] = string.Join("\n", new[] { request.System }.Concat(request.Messages.Select(message => message.Content)).Where(part => part is not null));
                if (request.MaxTokens is { } limit) body["max_tokens"] = limit;
                break;
            default:
                body["messages"] = Messages(request, includeSystem: true);
                if (request.MaxTokens is { } most) body["max_tokens"] = most;
                break;
        }
        return body;
    }

    private static JsonArray Messages(ModelRequest request, bool includeSystem)
    {
        var messages = new JsonArray();
        if (includeSystem && request.System is not null) messages.Add(new JsonObject { ["role"] = "system", ["content"] = request.System });
        foreach (var message in request.Messages) messages.Add(new JsonObject { ["role"] = message.Role, ["content"] = message.Content });
        return messages;
    }

    private ModelAnswer Read(JsonNode reply, double latency)
    {
        var usage = reply["usage"];
        if (target.Provider == Provider.Anthropic)
        {
            var text = string.Concat(reply["content"]!.AsArray().Where(part => (string?)part!["type"] == "text").Select(part => (string?)part!["text"]));
            return new ModelAnswer(text, (int?)usage?["input_tokens"], (int?)usage?["output_tokens"], latency);
        }

        var choice = reply["choices"]![0]!;
        var answer = target.Provider == Provider.OpenAiCompletions ? (string?)choice["text"] : (string?)choice["message"]!["content"];
        return new ModelAnswer(answer ?? "", (int?)usage?["prompt_tokens"], (int?)usage?["completion_tokens"], latency);
    }

    private static string ErrorMessage(string body)
    {
        try
        {
            var error = JsonNode.Parse(body)?["error"];
            var message = error is JsonObject ? (string?)error["message"] : (string?)error;
            if (!string.IsNullOrWhiteSpace(message)) return message;
        }
        catch (JsonException)
        {
        }
        return body.Length > 200 ? body[..200] + "…" : body.Length == 0 ? "no details given" : body;
    }
}
