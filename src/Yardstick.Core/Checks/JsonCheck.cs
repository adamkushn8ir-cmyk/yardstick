using System.Globalization;
using System.Text.Json;

namespace Yardstick.Checks;

/// <summary>
/// The answer must hold valid JSON, with these values in it. Models often wrap JSON in a code fence
/// or a sentence, so the first object or list found in the answer is what gets read.
/// </summary>
public sealed class JsonCheck(IReadOnlyDictionary<string, object?> expected) : TextCheck
{
    public override string Description => expected.Count == 0
        ? "is valid JSON"
        : "JSON has " + string.Join(", ", expected.Select(pair => $"{pair.Key} = {Show(pair.Value)}"));

    protected override CheckOutcome Evaluate(string answer)
    {
        if (!TryFindJson(answer, out var document)) return CheckOutcome.Fail("There is no valid JSON in the answer.");
        using (document)
        {
            foreach (var (path, wanted) in expected)
            {
                if (!TryFollow(document.RootElement, path, out var actual)) return CheckOutcome.Fail($"It has no \"{path}\".");
                if (!Same(actual, wanted)) return CheckOutcome.Fail($"\"{path}\" is {actual.GetRawText()}.");
            }
        }
        return CheckOutcome.Pass;
    }

    internal static bool TryFindJson(string text, out JsonDocument document)
    {
        for (var start = 0; start < text.Length; start++)
        {
            if (text[start] is not ('{' or '[')) continue;
            var reader = new Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(text[start..]), new JsonReaderOptions { AllowTrailingCommas = true });
            try
            {
                // Reads one complete value and stops, so anything written after the JSON is ignored.
                if (JsonDocument.TryParseValue(ref reader, out var parsed))
                {
                    document = parsed;
                    return true;
                }
            }
            catch (JsonException)
            {
            }
        }
        document = null!;
        return false;
    }

    /// <summary>Follows a dotted path such as <c>items.0.name</c>.</summary>
    internal static bool TryFollow(JsonElement element, string path, out JsonElement found)
    {
        found = element;
        foreach (var part in path.Split('.'))
        {
            if (found.ValueKind == JsonValueKind.Object)
            {
                var match = found.EnumerateObject().FirstOrDefault(property => string.Equals(property.Name, part, StringComparison.OrdinalIgnoreCase));
                if (match.Value.ValueKind == JsonValueKind.Undefined) return false;
                found = match.Value;
            }
            else if (found.ValueKind == JsonValueKind.Array && int.TryParse(part, out var index) && index >= 0 && index < found.GetArrayLength())
            {
                found = found[index];
            }
            else
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Types count, because code reading the JSON will care: <c>court: 3</c> wants the number 3 and
    /// is not satisfied by the text "3". Write <c>court: "3"</c> to ask for text.
    /// </summary>
    internal static bool Same(JsonElement actual, object? wanted)
    {
        switch (wanted)
        {
            case null:
                return actual.ValueKind == JsonValueKind.Null;
            case List<object> list:
                return actual.ValueKind == JsonValueKind.Array && actual.GetArrayLength() == list.Count && actual.EnumerateArray().Zip(list).All(pair => Same(pair.First, pair.Second));
            case Suites.QuotedText quoted:
                return actual.ValueKind == JsonValueKind.String && SameText(actual.GetString()!, quoted.Value);
            case string text when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number):
                return actual.ValueKind == JsonValueKind.Number && Math.Abs(actual.GetDouble() - number) < 1e-9;
            case string text when text is "true" or "false":
                return actual.ValueKind == (text == "true" ? JsonValueKind.True : JsonValueKind.False);
            case string text:
                return actual.ValueKind == JsonValueKind.String && SameText(actual.GetString()!, text);
            default:
                return false;
        }

        static bool SameText(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    internal static string Show(object? value) => value switch
    {
        null => "null",
        List<object> list => "[" + string.Join(", ", list.Select(Show)) + "]",
        _ => value.ToString()!,
    };
}
