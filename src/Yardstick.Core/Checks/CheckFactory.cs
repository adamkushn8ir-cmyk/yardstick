using Yardstick.Suites;

namespace Yardstick.Checks;

/// <summary>Turns one entry under <c>checks:</c> into the check it names.</summary>
public static class CheckFactory
{
    public static readonly IReadOnlyList<string> Kinds =
    [
        "contains", "contains_any", "not_contains", "equals", "regex", "number", "json",
        "max_words", "min_words", "max_chars", "similar_to", "max_latency_ms", "judge",
    ];

    public static ICheck Create(YamlValue value, string caseId)
    {
        var where = $"Case '{caseId}', {value.Path}";
        if (!value.IsMap || value.Keys.Count() == 0) throw new SuiteException($"{where}: a check looks like 'contains: \"text\"'.");

        var kind = value.Keys.First();
        var argument = value[kind];
        var options = value.Keys.Skip(1).ToArray();
        ICheck check = kind switch
        {
            "contains" => new ContainsCheck(Phrases(), Quantifier.All, CaseSensitive()),
            "contains_any" => new ContainsCheck(Phrases(), Quantifier.Any, CaseSensitive()),
            "not_contains" => new ContainsCheck(Phrases(), Quantifier.None, CaseSensitive()),
            "equals" => new EqualsCheck(argument.Text),
            "regex" => new RegexCheck(argument.Text, where),
            "number" => new NumberCheck(argument.Number, value["tolerance"].NumberOrNull ?? 0),
            "json" => new JsonCheck(JsonFields()),
            "max_words" => new LengthCheck(null, argument.Whole, null),
            "min_words" => new LengthCheck(argument.Whole, null, null),
            "max_chars" => new LengthCheck(null, null, argument.Whole),
            "similar_to" => new SimilarityCheck(argument.Text, value["at_least"].NumberOrNull ?? 0.5),
            "max_latency_ms" => new LatencyCheck(argument.Number),
            "judge" => new JudgeCheck(argument.Text),
            _ => throw new SuiteException($"{where}: there is no check called '{kind}'. The checks are: {string.Join(", ", Kinds)}."),
        };

        var allowed = kind switch
        {
            "contains" or "contains_any" or "not_contains" => new[] { "case_sensitive" },
            "number" => ["tolerance"],
            "similar_to" => ["at_least"],
            _ => [],
        };
        if (options.Except(allowed).FirstOrDefault() is { } unknown)
            throw new SuiteException($"{where}: '{unknown}' does not go with '{kind}'. Put each check in its own '- ' entry.");
        return check;

        IReadOnlyList<string> Phrases()
        {
            var phrases = argument.Texts;
            if (phrases.Count == 0 || phrases.Any(string.IsNullOrEmpty)) throw new SuiteException($"{where}: '{kind}' needs some text to look for.");
            return phrases;
        }

        bool CaseSensitive() => !value["case_sensitive"].IsMissing && value["case_sensitive"].Flag;

        IReadOnlyDictionary<string, object?> JsonFields()
        {
            // "json: true" only asks for valid JSON. A map underneath also asks for values.
            if (argument.IsScalar) return argument.Flag ? new Dictionary<string, object?>() : throw new SuiteException($"{where}: use 'json: true', or list the values expected.");
            if (!argument.IsMap) throw new SuiteException($"{where}: 'json' takes 'true' or a list of 'field: value' lines.");
            return argument.Keys.ToDictionary(key => key, key => argument[key].Raw);
        }
    }
}
