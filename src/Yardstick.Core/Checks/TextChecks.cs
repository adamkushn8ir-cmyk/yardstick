using System.Globalization;
using System.Text.RegularExpressions;

namespace Yardstick.Checks;

public enum Quantifier { All, Any, None }

/// <summary>Looks for phrases in the answer, ignoring upper and lower case unless told not to.</summary>
public sealed class ContainsCheck(IReadOnlyList<string> phrases, Quantifier quantifier, bool caseSensitive) : TextCheck
{
    public override string Description
    {
        get
        {
            var quoted = string.Join(", ", phrases.Select(phrase => $"\"{phrase}\""));
            return quantifier switch
            {
                Quantifier.None => $"does not contain {quoted}",
                Quantifier.Any when phrases.Count > 1 => $"contains any of {quoted}",
                _ => $"contains {quoted}",
            };
        }
    }

    protected override CheckOutcome Evaluate(string answer)
    {
        var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var found = phrases.Where(phrase => answer.Contains(phrase, comparison)).ToArray();
        return quantifier switch
        {
            Quantifier.None => found.Length == 0 ? CheckOutcome.Pass : CheckOutcome.Fail($"It says \"{found[0]}\"."),
            Quantifier.Any => found.Length > 0 ? CheckOutcome.Pass : CheckOutcome.Fail("None of them appear."),
            _ => found.Length == phrases.Count ? CheckOutcome.Pass : CheckOutcome.Fail($"\"{phrases.Except(found).First()}\" does not appear."),
        };
    }
}

/// <summary>The whole answer, give or take case, surrounding space and a full stop.</summary>
public sealed class EqualsCheck(string expected) : TextCheck
{
    public override string Description => $"equals \"{expected}\"";

    protected override CheckOutcome Evaluate(string answer) =>
        string.Equals(Tidy(answer), Tidy(expected), StringComparison.OrdinalIgnoreCase) ? CheckOutcome.Pass : CheckOutcome.Fail($"It was \"{Shorten(answer.Trim())}\".");

    private static string Tidy(string text) => text.Trim().Trim('"', '\'', '`', '*').TrimEnd('.', '!').Trim();

    internal static string Shorten(string text) => text.Length <= 80 ? text : text[..77] + "…";
}

public sealed class RegexCheck : TextCheck
{
    private readonly Regex _pattern;

    public RegexCheck(string pattern, string where)
    {
        try
        {
            _pattern = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        }
        catch (ArgumentException exception)
        {
            throw new Suites.SuiteException($"{where}: that pattern is not valid ({exception.Message}).");
        }
    }

    public override string Description => $"matches /{_pattern}/";

    protected override CheckOutcome Evaluate(string answer) => _pattern.IsMatch(answer) ? CheckOutcome.Pass : CheckOutcome.Fail("No part of the answer matches.");
}

/// <summary>
/// Reads the answer's final number and compares it. Models show their working, so the last number
/// is the one they settled on; thousands separators, currency signs and percent signs are ignored.
/// </summary>
public sealed partial class NumberCheck(double expected, double tolerance) : TextCheck
{
    public override string Description => tolerance > 0
        ? $"number is {Format(expected)} ± {Format(tolerance)}"
        : $"number is {Format(expected)}";

    [GeneratedRegex(@"-?\d[\d,]*(?:\.\d+)?|-?\.\d+")]
    private static partial Regex Numbers();

    protected override CheckOutcome Evaluate(string answer)
    {
        var matches = Numbers().Matches(answer);
        if (matches.Count == 0) return CheckOutcome.Fail("There is no number in the answer.");
        var text = matches[^1].Value.Replace(",", "").TrimEnd('.');
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var actual)) return CheckOutcome.Fail($"\"{matches[^1].Value}\" could not be read as a number.");
        return Math.Abs(actual - expected) <= tolerance + 1e-9 ? CheckOutcome.Pass : CheckOutcome.Fail($"Its final number is {Format(actual)}.");
    }

    private static string Format(double value) => value.ToString("0.########", CultureInfo.InvariantCulture);
}

public sealed class LengthCheck(int? minimumWords, int? maximumWords, int? maximumCharacters) : TextCheck
{
    public override string Description => string.Join(", ", new[]
    {
        minimumWords is { } least ? $"at least {least} words" : null,
        maximumWords is { } most ? $"at most {most} words" : null,
        maximumCharacters is { } characters ? $"at most {characters} characters" : null,
    }.Where(part => part is not null));

    protected override CheckOutcome Evaluate(string answer)
    {
        var words = TextTools.Words(answer).Count;
        if (minimumWords is { } least && words < least) return CheckOutcome.Fail($"It is {words} words.");
        if (maximumWords is { } most && words > most) return CheckOutcome.Fail($"It is {words} words.");
        if (maximumCharacters is { } characters && answer.Trim().Length > characters) return CheckOutcome.Fail($"It is {answer.Trim().Length} characters.");
        return CheckOutcome.Pass;
    }
}

/// <summary>
/// How much of a reference answer's wording the answer shares, from 0 to 1. Rough, but it needs no
/// second model and gives the same score every time.
/// </summary>
public sealed class SimilarityCheck(string reference, double atLeast) : TextCheck
{
    public override string Description => $"at least {atLeast:P0} like \"{EqualsCheck.Shorten(reference)}\"";

    protected override CheckOutcome Evaluate(string answer)
    {
        var score = TextTools.WordOverlap(answer, reference);
        return score >= atLeast ? CheckOutcome.Pass : CheckOutcome.Fail($"It is {score:P0} alike.");
    }
}

/// <summary>Fails an answer that took too long, however good it is.</summary>
public sealed class LatencyCheck(double maximumMilliseconds) : ICheck
{
    public string Description => $"answers within {maximumMilliseconds:N0} ms";

    public ValueTask<CheckOutcome> EvaluateAsync(CheckContext context, CancellationToken cancellation) =>
        new(context.Answer.LatencyMs <= maximumMilliseconds ? CheckOutcome.Pass : CheckOutcome.Fail($"It took {context.Answer.LatencyMs:N0} ms."));
}

public static partial class TextTools
{
    [GeneratedRegex(@"[\p{L}\p{N}]+(?:['’][\p{L}]+)?")]
    private static partial Regex WordPattern();

    public static List<string> Words(string text) => [.. WordPattern().Matches(text).Select(match => match.Value.ToLowerInvariant())];

    /// <summary>The F1 score of the two texts' words: high only when each covers most of the other.</summary>
    public static double WordOverlap(string answer, string reference)
    {
        var given = Words(answer);
        var wanted = Words(reference);
        if (given.Count == 0 || wanted.Count == 0) return given.Count == wanted.Count ? 1 : 0;

        var remaining = wanted.GroupBy(word => word).ToDictionary(group => group.Key, group => group.Count());
        var shared = 0;
        foreach (var word in given)
        {
            if (remaining.TryGetValue(word, out var count) && count > 0)
            {
                remaining[word] = count - 1;
                shared++;
            }
        }
        if (shared == 0) return 0;
        var precision = shared / (double)given.Count;
        var recall = shared / (double)wanted.Count;
        return 2 * precision * recall / (precision + recall);
    }
}
