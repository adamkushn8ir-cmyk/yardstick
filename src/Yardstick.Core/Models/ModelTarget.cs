using Yardstick.Suites;

namespace Yardstick.Models;

public enum Provider
{
    /// <summary>Anything that speaks OpenAI's chat API: OpenAI itself, Ollama, LM Studio, llama.cpp, vLLM.</summary>
    OpenAi,

    /// <summary>The older text-completion API, for models that continue text and were not trained to chat.</summary>
    OpenAiCompletions,

    Anthropic,
}

/// <summary>One model that can be tested, as set up in <c>yardstick.yaml</c>.</summary>
/// <param name="InputPrice">Price per million input tokens, to estimate what a run cost.</param>
public sealed record ModelTarget(
    string Name,
    Provider Provider,
    string Url,
    string Model,
    string? KeyVariable,
    double? InputPrice,
    double? OutputPrice,
    double? RequestsPerMinute)
{
    /// <summary>Everything that changes what the model would answer. A cached answer is only reused when this matches.</summary>
    public string Identity => $"{Provider}|{Url}|{Model}";

    public double? Cost(long inputTokens, long outputTokens) =>
        InputPrice is null && OutputPrice is null ? null : (inputTokens * (InputPrice ?? 0) + outputTokens * (OutputPrice ?? 0)) / 1_000_000;
}

public static class ModelTargets
{
    public const string FileName = "yardstick.yaml";

    public static IReadOnlyDictionary<string, ModelTarget> LoadFile(string path)
    {
        if (!File.Exists(path)) throw new SuiteException($"No {FileName} was found. Run 'yardstick init' to make one, or pass --config.");
        return Parse(File.ReadAllText(path), Path.GetFileName(path));
    }

    public static IReadOnlyDictionary<string, ModelTarget> Parse(string yaml, string file = FileName)
    {
        var root = YamlValue.Parse(yaml, file);
        root.AllowOnly("models");
        var models = root["models"];
        if (!models.IsMap) throw new SuiteException($"{file} should have a 'models:' section.");

        var targets = new Dictionary<string, ModelTarget>(StringComparer.Ordinal);
        foreach (var name in models.Keys)
        {
            var entry = models[name];
            entry.AllowOnly("provider", "url", "model", "key_env", "price", "requests_per_minute");
            var provider = entry["provider"].TextOrNull switch
            {
                null or "openai" => Provider.OpenAi,
                "openai-completions" => Provider.OpenAiCompletions,
                "anthropic" => Provider.Anthropic,
                var other => throw new SuiteException($"models.{name}.provider is '{other}'. Use openai, openai-completions or anthropic."),
            };
            var url = entry["url"].TextOrNull ?? (provider == Provider.Anthropic ? "https://api.anthropic.com/v1" : "https://api.openai.com/v1");
            if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("http" or "https"))
                throw new SuiteException($"models.{name}.url should be a web address starting with http:// or https://.");

            var price = entry["price"];
            price.AllowOnly("input", "output");
            targets[name] = new ModelTarget(
                name, provider, url.TrimEnd('/'),
                entry["model"].TextOrNull ?? throw new SuiteException($"models.{name} needs a 'model:'."),
                entry["key_env"].TextOrNull,
                price["input"].NumberOrNull, price["output"].NumberOrNull,
                entry["requests_per_minute"].NumberOrNull);
        }
        if (targets.Count == 0) throw new SuiteException($"{file} lists no models.");
        return targets;
    }
}
