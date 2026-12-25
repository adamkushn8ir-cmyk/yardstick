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
        var tools = request.Tools is { Count: > 0 } ? request.Tools : null;

        switch (target.Provider)
        {
            case Provider.Anthropic:
                body["max_tokens"] = request.MaxTokens ?? 1024;
                if (request.System is not null) body["system"] = request.System;
                body["messages"] = AnthropicMessages(request);
                if (tools is not null) body["tools"] = new JsonArray([.. tools.Select(tool => new JsonObject { ["name"] = tool.Name, ["description"] = tool.Description ?? "", ["input_schema"] = Schema(tool) })]);
                break;
            case Provider.OpenAiCompletions:
                if (tools is not null) throw new ModelException($"{target.Name} only continues text, so it cannot be given tools. Use a chat model for this suite.");
                // A model that only continues text gets the conversation as plain text to carry on from.
                body["prompt"] = string.Join("\n", new[] { request.System }.Concat(request.Messages.Select(message => message.Content)).Where(part => part is not null));
                if (request.MaxTokens is { } limit) body["max_tokens"] = limit;
                break;
            default:
                body["messages"] = OpenAiMessages(request);
                if (request.MaxTokens is { } most) body["max_tokens"] = most;
                if (tools is not null)
                {
                    body["tools"] = new JsonArray([.. tools.Select(tool => new JsonObject
                    {
                        ["type"] = "function",
                        ["function"] = new JsonObject { ["name"] = tool.Name, ["description"] = tool.Description ?? "", ["parameters"] = Schema(tool) },
                    })]);
                    body["tool_choice"] = "auto";
                }
                break;
        }
        return body;
    }

    /// <summary>What a tool takes, as the JSON Schema both APIs ask for.</summary>
    private static JsonObject Schema(ToolDefinition tool)
    {
        var properties = new JsonObject();
        foreach (var parameter in tool.Parameters)
        {
            var property = new JsonObject { ["type"] = parameter.Type };
            if (parameter.Description is not null) property["description"] = parameter.Description;
            if (parameter.OneOf is not null) property["enum"] = new JsonArray([.. parameter.OneOf.Select(value => (JsonNode)value)]);
            properties[parameter.Name] = property;
        }
        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = new JsonArray([.. tool.Parameters.Where(parameter => parameter.Required).Select(parameter => (JsonNode)parameter.Name)]),
        };
    }

    private static JsonArray OpenAiMessages(ModelRequest request)
    {
        var messages = new JsonArray();
        if (request.System is not null) messages.Add(new JsonObject { ["role"] = "system", ["content"] = request.System });
        foreach (var message in request.Messages)
        {
            var item = new JsonObject { ["role"] = message.Role, ["content"] = message.Content };
            if (message.ToolCallId is not null) item["tool_call_id"] = message.ToolCallId;
            if (message.ToolCalls is { Count: > 0 } calls)
            {
                item["tool_calls"] = new JsonArray([.. calls.Select(call => new JsonObject
                {
                    ["id"] = call.Id,
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = call.Name, ["arguments"] = call.Arguments },
                })]);
            }
            messages.Add(item);
        }
        return messages;
    }

    /// <summary>
    /// Anthropic's shape: a call is a block inside the assistant's message, and the results of the
    /// calls in one message all go back together in a single message from the user.
    /// </summary>
    private static JsonArray AnthropicMessages(ModelRequest request)
    {
        var messages = new JsonArray();
        JsonArray? results = null;
        foreach (var message in request.Messages)
        {
            if (message.Role == "tool")
            {
                if (results is null)
                {
                    results = [];
                    messages.Add(new JsonObject { ["role"] = "user", ["content"] = results });
                }
                results.Add(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = message.ToolCallId, ["content"] = message.Content });
                continue;
            }
            results = null;
            if (message.ToolCalls is { Count: > 0 } calls)
            {
                var blocks = new JsonArray();
                if (message.Content.Length > 0) blocks.Add(new JsonObject { ["type"] = "text", ["text"] = message.Content });
                foreach (var call in calls)
                {
                    blocks.Add(new JsonObject { ["type"] = "tool_use", ["id"] = call.Id, ["name"] = call.Name, ["input"] = Parsed(call.Arguments) });
                }
                messages.Add(new JsonObject { ["role"] = message.Role, ["content"] = blocks });
                continue;
            }
            messages.Add(new JsonObject { ["role"] = message.Role, ["content"] = message.Content });
        }
        return messages;

        static JsonNode Parsed(string arguments)
        {
            try
            {
                return JsonNode.Parse(arguments) as JsonObject ?? new JsonObject();
            }
            catch (JsonException)
            {
                return new JsonObject();
            }
        }
    }

    private ModelAnswer Read(JsonNode reply, double latency)
    {
        var usage = reply["usage"];
        if (target.Provider == Provider.Anthropic)
        {
            var parts = reply["content"]!.AsArray();
            var text = string.Concat(parts.Where(part => (string?)part!["type"] == "text").Select(part => (string?)part!["text"]));
            var used = parts.Where(part => (string?)part!["type"] == "tool_use")
                .Select(part => new ToolCall((string?)part!["id"] ?? "", (string)part["name"]!, part["input"]?.ToJsonString() ?? "{}")).ToArray();
            return new ModelAnswer(text, (int?)usage?["input_tokens"], (int?)usage?["output_tokens"], latency, ToolCalls: used.Length > 0 ? used : null);
        }

        var choice = reply["choices"]![0]!;
        if (target.Provider == Provider.OpenAiCompletions) return new ModelAnswer((string?)choice["text"] ?? "", (int?)usage?["prompt_tokens"], (int?)usage?["completion_tokens"], latency);

        var message = choice["message"]!;
        // The arguments are text in OpenAI's own replies; a few servers send them as JSON already.
        var calls = (message["tool_calls"] as JsonArray)?.Select((call, index) => new ToolCall(
            (string?)call!["id"] ?? $"call_{index}",
            (string)call["function"]!["name"]!,
            call["function"]!["arguments"] switch { null => "{}", JsonValue value when value.TryGetValue<string>(out var written) => written, var other => other.ToJsonString() })).ToArray();
        return new ModelAnswer((string?)message["content"] ?? "", (int?)usage?["prompt_tokens"], (int?)usage?["completion_tokens"], latency, ToolCalls: calls is { Length: > 0 } ? calls : null);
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
