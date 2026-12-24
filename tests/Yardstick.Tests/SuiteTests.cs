using Yardstick.Suites;

namespace Yardstick.Tests;

public sealed class SuiteTests
{
    [Fact]
    public void ASuite_IsReadWithItsDefaultsCasesAndChecks()
    {
        var suite = SuiteLoader.Parse("""
            name: Club assistant
            system: Be brief.
            judge_model: big
            defaults: { temperature: 0, max_tokens: 150 }
            cases:
              - id: hours
                prompt: When do you open?
                tags: [facts, quick]
                checks:
                  - contains: [9am, Sunday]
                  - max_words: 20
              - messages:
                  - { role: user, content: Hi }
                  - { role: assistant, content: Hello! }
                  - { role: user, content: Book court 3 }
                temperature: 0.7
                checks:
                  - json: { court: 3 }
            """);

        Assert.Equal(("Club assistant", "Be brief.", "big", 0, 150), (suite.Name, suite.System, suite.JudgeModel, suite.Temperature, suite.MaxTokens));
        Assert.Equal(["hours", "case-2"], suite.Cases.Select(testCase => testCase.Id));
        Assert.Equal(["facts", "quick"], suite.Cases[0].Tags);
        Assert.Equal(["contains \"9am\", \"Sunday\"", "at most 20 words"], suite.Cases[0].Checks.Select(check => check.Description));
        Assert.Equal("Book court 3", suite.Cases[1].Prompt);
        Assert.Equal(3, suite.Cases[1].Messages.Count);
        Assert.Equal(0.7, suite.Cases[1].Temperature);
    }

    [Fact]
    public void TheFingerprint_ChangesWhenAPromptOrACheckDoes_AndOnlyThen()
    {
        static Suite With(string prompt, string check) => SuiteLoader.Parse($"cases:\n  - id: a\n    prompt: {prompt}\n    checks:\n      - contains: {check}\n");

        Assert.Equal(With("Hello", "x").Fingerprint, With("Hello", "x").Fingerprint);
        Assert.NotEqual(With("Hello", "x").Fingerprint, With("Hello there", "x").Fingerprint);
        Assert.NotEqual(With("Hello", "x").Fingerprint, With("Hello", "y").Fingerprint);
    }

    [Theory]
    [InlineData("cases:\n  - prompt: Hi\n    checks:\n      - contains: x\n    promt: typo", "'promt' is not something that goes here")]
    [InlineData("cases:\n  - id: a\n    checks:\n      - contains: x", "Case 'a' has no prompt")]
    [InlineData("cases:\n  - id: a\n    prompt: Hi", "Case 'a' has no checks, so it could never fail")]
    [InlineData("cases:\n  - id: a\n    prompt: Hi\n    checks:\n      - contains: x\n  - id: a\n    prompt: Hi\n    checks:\n      - contains: x", "both called 'a'")]
    [InlineData("cases:\n  - id: a\n    prompt: Hi\n    checks:\n      - includes: x", "no check called 'includes'. The checks are: contains")]
    [InlineData("cases:\n  - id: a\n    prompt: Hi\n    checks:\n      - regex: '('", "that pattern is not valid")]
    [InlineData("cases:\n  - id: a\n    prompt: Hi\n    checks:\n      - contains: x\n        max_words: 5", "'max_words' does not go with 'contains'")]
    [InlineData("cases:\n  - id: a\n    prompt: Hi\n    checks:\n      - number: lots", "should be a number")]
    [InlineData("cases:\n  - id: a\n    prompt: Hi\n    messages:\n      - { role: user, content: Hi }\n    checks:\n      - contains: x", "both prompt and messages")]
    [InlineData("cases:\n  - id: a\n    messages:\n      - { role: assistant, content: Hi }\n    checks:\n      - contains: x", "should end with one from the user")]
    [InlineData("name: Empty", "has no cases")]
    [InlineData("cases:\n  - id: a\n   prompt: [unclosed", "not valid YAML (line")]
    public void AMistakeInASuite_IsExplainedInTermsOfTheFile(string yaml, string expected)
    {
        var error = Assert.Throws<SuiteException>(() => SuiteLoader.Parse(yaml, "suite.yaml"));

        Assert.Contains(expected, error.Message);
    }
}
