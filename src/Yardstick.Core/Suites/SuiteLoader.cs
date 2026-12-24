using Yardstick.Checks;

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
        root.AllowOnly("name", "system", "defaults", "judge_model", "cases");

        var defaults = root["defaults"];
        defaults.AllowOnly("temperature", "max_tokens");

        var cases = new List<TestCase>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in root["cases"].Items)
        {
            var testCase = ParseCase(item, cases.Count + 1);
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
            cases);
    }

    private static TestCase ParseCase(YamlValue item, int number)
    {
        if (!item.IsMap) throw item.Wrong("a case with a prompt and checks");
        item.AllowOnly("id", "prompt", "messages", "checks", "tags", "system", "temperature", "max_tokens");
        var id = item["id"].TextOrNull ?? $"case-{number}";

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

        var checks = item["checks"].Items.Select(check => CheckFactory.Create(check, id)).ToArray();
        if (checks.Length == 0) throw new SuiteException($"Case '{id}' has no checks, so it could never fail.");

        return new TestCase(id, messages, checks, item["tags"].Texts, item["system"].TextOrNull, item["temperature"].NumberOrNull, item["max_tokens"].WholeOrNull);
    }
}
