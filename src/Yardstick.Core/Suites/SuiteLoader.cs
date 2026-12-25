using Yardstick.Checks;
using Yardstick.Models;

namespace Yardstick.Suites;

public static class SuiteLoader
{
    public static Suite LoadFile(string path)
    {
        if (!File.Exists(path)) throw new SuiteException($"Suite file not found: {path}");
        return Parse(File.ReadAllText(path), Path.GetFileName(path));
    }

    public static Suite Parse(string yaml, string file = "suite.yaml")
    {
        var root = YamlValue.Parse(yaml, file);
        if (!root.IsMap) throw new SuiteException($"{file} should start with 'name:' and 'cases:'.");
        root.AllowOnly("name", "system", "defaults", "judge_model", "tools", "cases");
        var tools = ParseTools(root["tools"]);

        var defaults = root["defaults"];
        defaults.AllowOnly("temperature", "max_tokens");

        var cases = new List<TestCase>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in root["cases"].Items)
        {
            var testCase = ParseCase(item, cases.Count + 1, tools);
            if (!seen.Add(testCase.Id)) throw new SuiteException($"Two cases are both called '{testCase.Id}'. Every case needs its own id.");
            cases.Add(testCase);
        }
        if (cases.Count == 0) throw new SuiteException($"{file} has no cases.");

        return new Suite(
            root["name"].TextOrNull ?? Path.GetFileNameWithoutExtension(file),
            root["system"].TextOrNull,
            defaults["temperature"].NumberOrNull,
            defaults["max_tokens"].WholeOrNull,
            root["judge_model"].TextOrNull,
            cases,
            tools);
    }

    private static readonly string[] ParameterTypes = ["string", "number", "integer", "boolean"];

    private static IReadOnlyList<ToolDefinition>? ParseTools(YamlValue list)
    {
        if (list.IsMissing) return null;
        var tools = new List<ToolDefinition>();
        foreach (var item in list.Items)
        {
            if (!item.IsMap) throw item.Wrong("a tool with a name and its parameters");
            item.AllowOnly("name", "description", "parameters");
            var name = item["name"].Text;
            if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Za-z0-9_-]{1,64}$")) throw new SuiteException($"{item.Path}.name is '{name}'. A tool's name is letters, digits, _ and -, with no spaces.");
            if (tools.Any(tool => tool.Name == name)) throw new SuiteException($"Two tools are both called '{name}'.");

            var parameters = new List<ToolParameter>();
            var listed = item["parameters"];
            if (!listed.IsMissing && !listed.IsMap) throw listed.Wrong("a list of 'name: type' lines");
            foreach (var key in listed.Keys)
            {
                var parameter = listed[key];
                // "court: integer" is enough. The longer form adds a description, a fixed set of values, or 'optional: true'.
                if (parameter.IsMap) parameter.AllowOnly("type", "description", "one_of", "optional");
                var type = parameter.IsMap ? parameter["type"].TextOrNull ?? "string" : parameter.Text;
                if (!ParameterTypes.Contains(type)) throw new SuiteException($"{parameter.Path} is '{type}'. A parameter is one of: {string.Join(", ", ParameterTypes)}.");
                var oneOf = parameter.IsMap && !parameter["one_of"].IsMissing ? parameter["one_of"].Texts : null;
                var optional = parameter.IsMap && !parameter["optional"].IsMissing && parameter["optional"].Flag;
                parameters.Add(new ToolParameter(key, type, parameter.IsMap ? parameter["description"].TextOrNull : null, !optional, oneOf));
            }
            tools.Add(new ToolDefinition(name, item["description"].TextOrNull, parameters));
        }
        if (tools.Count == 0) throw new SuiteException("'tools:' is there but lists none. Remove it, or add a tool.");
        return tools;
    }

    private static TestCase ParseCase(YamlValue item, int number, IReadOnlyList<ToolDefinition>? tools)
    {
        if (!item.IsMap) throw item.Wrong("a case with a prompt and checks");
        item.AllowOnly("id", "prompt", "messages", "turns", "checks", "tags", "system", "temperature", "max_tokens");
        var id = item["id"].TextOrNull ?? $"case-{number}";
        if (!item["turns"].IsMissing) return ParseConversation(item, id, tools);

        List<ChatMessage> messages;
        if (!item["messages"].IsMissing)
        {
            if (!item["prompt"].IsMissing) throw new SuiteException($"Case '{id}' has both prompt and messages. Use one.");
            messages = [.. item["messages"].Items.Select(message =>
            {
                message.AllowOnly("role", "content");
                var role = message["role"].Text;
                if (role is not ("user" or "assistant")) throw new SuiteException($"{message.Path}.role should be user or assistant.");
                return new ChatMessage(role, message["content"].Text);
            })];
            if (messages.Count == 0 || messages[^1].Role != "user") throw new SuiteException($"Case '{id}': messages should end with one from the user.");
        }
        else
        {
            if (item["prompt"].IsMissing) throw new SuiteException($"Case '{id}' has no prompt.");
            messages = [new ChatMessage("user", item["prompt"].Text)];
        }

        var checks = item["checks"].Items.Select(check => CheckFactory.Create(check, id, tools)).ToArray();
        if (checks.Length == 0) throw new SuiteException($"Case '{id}' has no checks, so it could never fail.");

        return new TestCase(id, messages, checks, item["tags"].Texts, item["system"].TextOrNull, item["temperature"].NumberOrNull, item["max_tokens"].WholeOrNull);
    }

    /// <summary>
    /// A conversation: the model answers each turn itself, and its own answers are what the next
    /// turn follows on from. Every turn can have checks on what the model says to it.
    /// </summary>
    private static TestCase ParseConversation(YamlValue item, string id, IReadOnlyList<ToolDefinition>? tools)
    {
        foreach (var key in new[] { "prompt", "messages", "checks" })
        {
            if (!item[key].IsMissing) throw new SuiteException($"Case '{id}' has both turns and {key}. With turns, each turn carries its own checks.");
        }

        var turns = new List<Turn>();
        foreach (var entry in item["turns"].Items)
        {
            if (!entry.IsMap) throw entry.Wrong("a turn: 'user:' or 'tool:', then its checks");
            entry.AllowOnly("user", "tool", "checks");
            var (fromUser, fromTool) = (!entry["user"].IsMissing, !entry["tool"].IsMissing);
            if (fromUser == fromTool) throw new SuiteException($"Case '{id}', {entry.Path}: a turn is either 'user:' (what is said next) or 'tool:' (what the tool gave back).");
            if (fromTool && tools is null) throw new SuiteException($"Case '{id}', {entry.Path}: a 'tool:' turn needs the suite to list its tools under 'tools:'.");
            var checks = entry["checks"].Items.Select(check => CheckFactory.Create(check, id, tools)).ToArray();
            turns.Add(new Turn(fromUser ? "user" : "tool", (fromUser ? entry["user"] : entry["tool"]).Text, checks));
        }
        if (turns.Count == 0) throw new SuiteException($"Case '{id}' has no turns.");
        if (turns[0].Role != "user") throw new SuiteException($"Case '{id}': the first turn is what the user says, so it starts 'user:'.");
        if (turns.All(turn => turn.Checks.Count == 0)) throw new SuiteException($"Case '{id}' has no checks, so it could never fail.");

        return new TestCase(
            id, [new ChatMessage("user", turns[0].Content)], turns[0].Checks, item["tags"].Texts,
            item["system"].TextOrNull, item["temperature"].NumberOrNull, item["max_tokens"].WholeOrNull,
            turns.Count > 1 ? [.. turns.Skip(1)] : null);
    }
}
