using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Yardstick.Suites;

/// <summary>A problem in a file the user wrote, said in terms of that file.</summary>
public sealed class SuiteException(string message) : Exception(message);

/// <summary>
/// A value read from YAML, remembering where in the file it came from so that a mistake can be
/// pointed at ("cases[3].checks[0]") and not just reported.
/// </summary>
public sealed class YamlValue
{
    private readonly object? _value;

    private YamlValue(object? value, string path)
    {
        _value = value;
        Path = path;
    }

    public string Path { get; }
    public bool IsMissing => _value is null;
    public bool IsMap => _value is Dictionary<object, object>;
    public bool IsList => _value is List<object>;
    public bool IsScalar => _value is string or QuotedText;

    public static YamlValue Parse(string text, string file)
    {
        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(text));
            return new YamlValue(stream.Documents.Count == 0 ? null : Convert(stream.Documents[0].RootNode), "");
        }
        catch (YamlException exception)
        {
            throw new SuiteException($"{file} is not valid YAML (line {exception.Start.Line}): {exception.InnerException?.Message ?? exception.Message}");
        }
    }

    private static object? Convert(YamlNode node) => node switch
    {
        YamlMappingNode map => map.Children.ToDictionary(pair => (object)((YamlScalarNode)pair.Key).Value!, pair => Convert(pair.Value)!),
        YamlSequenceNode list => list.Children.Select(item => Convert(item)!).ToList(),
        YamlScalarNode { Style: ScalarStyle.Plain, Value: null or "" or "~" or "null" } => null,
        // Whether a value was written in quotes is kept: 3 is a number, "3" is text.
        YamlScalarNode { Style: ScalarStyle.SingleQuoted or ScalarStyle.DoubleQuoted } scalar => new QuotedText(scalar.Value ?? ""),
        YamlScalarNode scalar => scalar.Value ?? "",
        _ => throw new SuiteException("Anchors and aliases are not supported."),
    };

    public YamlValue this[string key] =>
        _value is Dictionary<object, object> map && map.TryGetValue(key, out var value)
            ? new YamlValue(value, Join(key))
            : new YamlValue(null, Join(key));

    public IEnumerable<string> Keys => _value is Dictionary<object, object> map ? map.Keys.Select(key => key.ToString()!) : [];

    public IReadOnlyList<YamlValue> Items => _value switch
    {
        null => [],
        List<object> list => [.. list.Select((item, index) => new YamlValue(item, $"{Path}[{index}]"))],
        _ => throw Wrong("a list"),
    };

    public string Text => _value as string ?? (_value as QuotedText)?.Value ?? throw Wrong("text");
    public string? TextOrNull => IsMissing ? null : Text;

    /// <summary>One piece of text, or a list of them.</summary>
    public IReadOnlyList<string> Texts => IsMissing ? [] : IsList ? [.. Items.Select(item => item.Text)] : [Text];

    public double Number =>
        double.TryParse(_value as string, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number)
            ? number
            : throw Wrong("a number");

    public double? NumberOrNull => IsMissing ? null : Number;

    public int Whole => Number is var number && number == Math.Floor(number) ? (int)number : throw Wrong("a whole number");
    public int? WholeOrNull => IsMissing ? null : Whole;

    public bool Flag => (_value as string)?.ToLowerInvariant() switch
    {
        "true" or "yes" => true,
        "false" or "no" => false,
        _ => throw Wrong("true or false"),
    };

    /// <summary>The value as plain .NET objects: text, <see cref="QuotedText"/>, lists and dictionaries.</summary>
    public object? Raw => _value;

    public void AllowOnly(params string[] keys)
    {
        var unknown = Keys.Except(keys, StringComparer.Ordinal).ToArray();
        if (unknown.Length > 0)
            throw new SuiteException($"{Where}: '{unknown[0]}' is not something that goes here. Expected one of: {string.Join(", ", keys)}.");
    }

    public SuiteException Wrong(string expected) => new($"{Where} should be {expected}.");

    public string Where => Path.Length == 0 ? "The file" : Path;

    private string Join(string key) => Path.Length == 0 ? key : $"{Path}.{key}";
}

/// <summary>Text that was written inside quotes in the file, and so was meant as text whatever it looks like.</summary>
public sealed record QuotedText(string Value)
{
    public override string ToString() => $"\"{Value}\"";
}
