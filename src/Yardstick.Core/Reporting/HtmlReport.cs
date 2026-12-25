using System.Reflection;
using System.Text.Json;
using Yardstick.Checks;
using Yardstick.Comparing;
using Yardstick.Models;
using Yardstick.Running;

namespace Yardstick.Reporting;

/// <summary>Writes a run, or two runs side by side, as one HTML file that opens anywhere with nothing else needed.</summary>
public static class HtmlReport
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static string Render(RunResult run, RunResult? before = null, IReadOnlyDictionary<string, ModelTarget>? targets = null)
    {
        var comparison = before is null ? null : RunComparison.Of(before, run);
        var cases = comparison is not null
            ? comparison.Cases.Select(change => new { id = change.Id, change = (Change?)change.Change, reworded = change.Reworded, before = change.Before, after = change.After })
            : run.Cases.Select(testCase => new { id = testCase.Id, change = (Change?)null, reworded = false, before = (CaseResult?)null, after = (CaseResult?)testCase });

        var data = new
        {
            suite = run.Suite,
            before = before is null ? null : Side(before, targets),
            after = Side(run, targets),
            cases = cases.Select(item => new
            {
                item.id,
                item.change,
                item.reworded,
                prompt = (item.after ?? item.before)!.Prompt,
                tags = (item.after ?? item.before)!.Tags,
                before = Case(item.before),
                after = Case(item.after),
            }),
        };

        // "</" inside the data would end the script block early, so it is written another way.
        var json = JsonSerializer.Serialize(data, Json).Replace("</", "<\\/");
        return Template.Value.Replace("/*DATA*/null", json).Replace("{{TITLE}}", System.Net.WebUtility.HtmlEncode(run.Suite));
    }

    private static object Side(RunResult run, IReadOnlyDictionary<string, ModelTarget>? targets)
    {
        var summary = run.Summary;
        return new
        {
            model = run.Model,
            modelId = run.ModelId,
            started = run.StartedUtc,
            repeat = run.Repeat,
            summary,
            cost = targets is not null && targets.TryGetValue(run.Model, out var target) ? target.Cost(summary.InputTokens, summary.OutputTokens) : null,
        };
    }

    private static object? Case(CaseResult? result) => result is null
        ? null
        : new
        {
            status = result.Status,
            passRate = result.PassRate,
            attempts = result.Attempts.Select(attempt => new
            {
                attempt.Answer, attempt.LatencyMs, attempt.Error, attempt.Passed, attempt.Checks,
                calls = attempt.Calls?.Select(ToolCalls.Show),
                turns = attempt.Turns?.Select(turn => new { turn.Role, turn.Said, turn.Answer, calls = turn.Calls?.Select(ToolCalls.Show), turn.Checks, turn.Reached }),
            }),
        };

    /// <summary>Several runs of one suite as a grid: a row for each question, a column for each model.</summary>
    public static string RenderMatrix(IReadOnlyList<RunResult> runs, IReadOnlyDictionary<string, ModelTarget>? targets = null)
    {
        var ids = runs.SelectMany(run => run.Cases.Select(testCase => testCase.Id)).Distinct(StringComparer.Ordinal).ToArray();
        var data = new
        {
            suite = runs[0].Suite,
            started = runs.Max(run => run.StartedUtc),
            // Runs of differently worded suites can still be laid side by side, but the reader is told.
            sameTest = runs.Select(run => run.SuiteFingerprint).Distinct().Count() == 1,
            models = runs.Select(run => Side(run, targets)),
            cases = ids.Select(id =>
            {
                var cells = runs.Select(run => run.Cases.FirstOrDefault(testCase => testCase.Id == id)).ToArray();
                return new { id, prompt = cells.First(cell => cell is not null)!.Prompt, cells = cells.Select(Case) };
            }),
        };
        var json = JsonSerializer.Serialize(data, Json).Replace("</", "<\\/");
        return MatrixTemplate.Value.Replace("/*DATA*/null", json).Replace("{{TITLE}}", System.Net.WebUtility.HtmlEncode(runs[0].Suite));
    }

    /// <summary>Where the template says the shared look goes. The look itself is one file, house.css.</summary>
    private const string HouseStyleMarker = "/*! house.css */";

    // A report is one file that opens anywhere, so the look is written into it, lettering included.
    private static readonly Lazy<string> Template = new(() =>
        Read("report.html").Replace(HouseStyleMarker, Read("house.css"), StringComparison.Ordinal));

    private static readonly Lazy<string> MatrixTemplate = new(() =>
        Read("matrix.html").Replace(HouseStyleMarker, Read("house.css"), StringComparison.Ordinal));

    private static string Read(string file)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Yardstick.Reporting." + file)
            ?? throw new InvalidOperationException($"The report is missing {file} from this build.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
