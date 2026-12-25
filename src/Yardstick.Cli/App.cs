using Yardstick.Checks;
using Yardstick.Comparing;
using Yardstick.Models;
using Yardstick.Reporting;
using Yardstick.Running;
using Yardstick.Suites;

namespace Yardstick.Cli;

/// <summary>The command line, written so the tests can drive it exactly as a person would.</summary>
public sealed class App(TextWriter output, TextWriter errors, string workingDirectory, HttpMessageHandler? http = null, bool colour = false)
{
    private const string Help = """
        Yardstick tests AI models the way unit tests test code.

          run <suite.yaml> --model <name>     Ask every question and check the answers
              [--repeat 3] [--concurrency 4] [--tag <tag>] [--judge <model>]
              [--compare-to <run.json>] [--report <file.html>] [--out <run.json>] [--no-cache]
          matrix <suite.yaml> --models a,b,c  Ask several models the same questions, side by side
              [--report <grid.html>] [--repeat 3] [--tag <tag>] [--no-cache]
          matrix <run.json> <run.json> ...    The same grid from runs already saved  [--report <grid.html>]
          compare <before.json> <after.json>  Show what broke and what was fixed  [--report <file.html>]
          report <run.json>                   Write a run as a web page  [--compare-to <run.json>] [--out <file.html>]
          checks                              List the checks a case can use
          init                                Make a starter yardstick.yaml and suite

        run and compare exit with 1 when something fails or breaks, so they can gate a build.
        """;

    public async Task<int> RunAsync(string[] args, CancellationToken cancellation = default)
    {
        try
        {
            if (args.Length == 0 || args[0] is "help" or "--help" or "-h")
            {
                output.WriteLine(Help);
                return 0;
            }
            var arguments = new Arguments(args.AsSpan(1));
            return args[0] switch
            {
                "run" => await RunSuiteAsync(arguments, cancellation),
                "matrix" => await MatrixAsync(arguments, cancellation),
                "compare" => Compare(arguments),
                "report" => Report(arguments),
                "checks" => Checks(),
                "init" => Init(),
                _ => throw new SuiteException($"There is no '{args[0]}' command. Run 'yardstick help' to see them."),
            };
        }
        catch (SuiteException exception)
        {
            errors.WriteLine(exception.Message);
            return 2;
        }
    }

    private async Task<int> RunSuiteAsync(Arguments arguments, CancellationToken cancellation)
    {
        var suite = SuiteLoader.LoadFile(Resolve(arguments.Positional(0, "a suite file")));
        var targets = ModelTargets.LoadFile(Resolve(arguments.Option("config") ?? ModelTargets.FileName));
        var target = Find(targets, arguments.Option("model") ?? (targets.Count == 1 ? targets.Keys.Single() : throw new SuiteException("Say which model to test with --model.")));
        var cache = arguments.Flag("no-cache") ? null : Resolve(Path.Combine(".yardstick", "cache"));
        var before = arguments.Option("compare-to") is { } earlier ? RunResult.Load(Resolve(earlier)) : null;

        using var client = new HttpClient(http ?? new HttpClientHandler(), disposeHandler: http is null) { Timeout = TimeSpan.FromMinutes(5) };
        var judgeName = arguments.Option("judge") ?? suite.JudgeModel;
        var judge = judgeName is null ? null : ModelClients.Create(Find(targets, judgeName), client, cache);
        var runner = new Runner(ModelClients.Create(target, client, cache), judge);
        var options = new RunOptions
        {
            Repeat = arguments.Whole("repeat") ?? 1,
            Concurrency = arguments.Whole("concurrency") ?? 4,
            Tags = arguments.Options("tag"),
        };

        output.WriteLine($"{suite.Name} · {target.Name} ({target.Model})");
        output.WriteLine();
        var printing = new Lock();
        var run = await runner.RunAsync(suite, target, options, finished =>
        {
            lock (printing) PrintCase(finished);
        }, cancellation);

        var summary = run.Summary;
        output.WriteLine();
        output.WriteLine($"{summary.Passed} of {summary.Cases} pass" + (summary.Flaky > 0 ? $", {summary.Flaky} flaky" : "")
            + $" · typical answer {summary.MedianLatencyMs:N0} ms"
            + (target.Cost(summary.InputTokens, summary.OutputTokens) is { } cost ? $" · ${cost.ToString(cost >= 0.01 ? "0.00" : "0.######", System.Globalization.CultureInfo.InvariantCulture)}" : "")
            + (summary.FromCache > 0 ? $" · {summary.FromCache} of {summary.Attempts} answers from cache" : ""));

        var saved = Resolve(arguments.Option("out") ?? Path.Combine("runs", run.Id + ".json"));
        run.Save(saved);
        output.WriteLine($"Saved {Path.GetRelativePath(workingDirectory, saved)}");
        WriteReport(arguments.Option("report"), run, before, targets);

        if (before is null) return summary.Passed == summary.Cases ? 0 : 1;
        // Measured against an earlier run, only something that used to pass and no longer does is a failure.
        output.WriteLine();
        return PrintComparison(RunComparison.Of(before, run));
    }

    /// <summary>One suite, several models, one grid: which questions each gets right, and what each costs in time.</summary>
    private async Task<int> MatrixAsync(Arguments arguments, CancellationToken cancellation)
    {
        var first = arguments.Positional(0, "a suite file, or two or more saved runs");
        List<RunResult> runs = [];
        IReadOnlyDictionary<string, ModelTarget>? targets = null;

        if (first.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            runs.AddRange(arguments.Positionals.Select(path => RunResult.Load(Resolve(path))));
            if (runs.Count < 2) throw new SuiteException("A grid needs at least two runs to lay side by side.");
        }
        else
        {
            var suite = SuiteLoader.LoadFile(Resolve(first));
            targets = ModelTargets.LoadFile(Resolve(arguments.Option("config") ?? ModelTargets.FileName));
            // Without --models, every model in yardstick.yaml sits the test.
            var names = arguments.Option("models") is { } listed ? listed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [.. targets.Keys];
            if (names.Length < 2) throw new SuiteException("A grid needs at least two models. Name them with --models a,b.");
            if (names.Distinct().Count() != names.Length) throw new SuiteException("--models names the same model twice.");
            var chosen = names.Select(name => Find(targets, name)).ToArray();
            var cache = arguments.Flag("no-cache") ? null : Resolve(Path.Combine(".yardstick", "cache"));
            var options = new RunOptions { Repeat = arguments.Whole("repeat") ?? 1, Concurrency = arguments.Whole("concurrency") ?? 4, Tags = arguments.Options("tag") };

            using var client = new HttpClient(http ?? new HttpClientHandler(), disposeHandler: http is null) { Timeout = TimeSpan.FromMinutes(5) };
            var judgeName = arguments.Option("judge") ?? suite.JudgeModel;
            var judge = judgeName is null ? null : ModelClients.Create(Find(targets, judgeName), client, cache);
            output.WriteLine($"{suite.Name} · {chosen.Length} models");
            output.WriteLine();
            foreach (var target in chosen)
            {
                // One model at a time: a local model answering for two runs at once would make both look slow.
                var run = await new Runner(ModelClients.Create(target, client, cache), judge).RunAsync(suite, target, options, null, cancellation);
                var saved = Resolve(Path.Combine("runs", run.Id + ".json"));
                run.Save(saved);
                runs.Add(run);
                output.WriteLine($"  {target.Name}  {run.Summary.Passed} of {run.Summary.Cases} pass  ·  saved {Path.GetRelativePath(workingDirectory, saved)}");
            }
            output.WriteLine();
        }

        PrintMatrix(runs);
        if (arguments.Option("report") is { } path)
        {
            var full = Resolve(path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, HtmlReport.RenderMatrix(runs, targets));
            output.WriteLine($"Wrote {Path.GetRelativePath(workingDirectory, full)}");
        }
        return 0;
    }

    private void PrintMatrix(IReadOnlyList<RunResult> runs)
    {
        var ids = runs.SelectMany(run => run.Cases.Select(testCase => testCase.Id)).Distinct(StringComparer.Ordinal).ToArray();
        var names = runs.Select(run => run.Model).ToArray();
        if (runs.Select(run => run.SuiteFingerprint).Distinct().Count() > 1)
        {
            output.WriteLine("These runs did not all sit the same wording of the test.");
            output.WriteLine();
        }
        var first = Math.Max(ids.Max(id => id.Length), "typical answer".Length) + 2;
        var widths = names.Select((name, index) => Math.Max(Math.Max(name.Length, $"{runs[index].Summary.MedianLatencyMs:N0} ms".Length), $"{runs[index].Summary.Passed} of {runs[index].Summary.Cases}".Length) + 2).ToArray();

        output.WriteLine((new string(' ', first) + string.Concat(names.Select((name, index) => Centre(name, widths[index])))).TrimEnd());
        foreach (var id in ids)
        {
            var line = id.PadRight(first);
            for (var index = 0; index < runs.Count; index++)
            {
                var (mark, tint) = runs[index].Cases.FirstOrDefault(testCase => testCase.Id == id)?.Status switch
                {
                    CaseStatus.Passed => ("✓", "32"),
                    CaseStatus.Flaky => ("~", "33"),
                    CaseStatus.Failed => ("✗", "31"),
                    _ => ("·", "0"),
                };
                // Padded before it is coloured, so the colour codes do not throw the columns out.
                var padded = Centre(mark, widths[index]);
                line += padded.Replace(mark, Paint(mark, tint));
            }
            output.WriteLine(line.TrimEnd());
        }
        output.WriteLine();
        output.WriteLine("pass".PadRight(first) + string.Concat(runs.Select((run, index) => Centre($"{run.Summary.Passed} of {run.Summary.Cases}", widths[index]))).TrimEnd());
        output.WriteLine("typical answer".PadRight(first) + string.Concat(runs.Select((run, index) => Centre($"{run.Summary.MedianLatencyMs:N0} ms", widths[index]))).TrimEnd());

        static string Centre(string text, int width)
        {
            var left = (width - text.Length) / 2;
            return new string(' ', left) + text + new string(' ', width - text.Length - left);
        }
    }

    private int Compare(Arguments arguments)
    {
        var (earlier, later) = (arguments.Positional(0, "the earlier run"), arguments.Positional(1, "the later run"));
        var before = RunResult.Load(Resolve(earlier));
        var after = RunResult.Load(Resolve(later));
        WriteReport(arguments.Option("report"), after, before, null);
        return PrintComparison(RunComparison.Of(before, after));
    }

    private int Report(Arguments arguments)
    {
        var run = RunResult.Load(Resolve(arguments.Positional(0, "a run file")));
        var before = arguments.Option("compare-to") is { } earlier ? RunResult.Load(Resolve(earlier)) : null;
        WriteReport(arguments.Option("out") ?? "report.html", run, before, null);
        return 0;
    }

    private int Checks()
    {
        output.WriteLine("""
            - contains: "9am"                 the answer includes this (a list means all of them)
            - contains_any: [yes, correct]    includes at least one
            - not_contains: "sorry"           includes none of these
            - equals: "Paris"                 the whole answer, ignoring case and a final full stop
            - regex: "^\d{4}-\d{2}-\d{2}$"     matches a pattern
            - number: 42                      its last number is this   (tolerance: 0.5)
            - json: { court: 3 }              holds JSON with these values   (json: true for any JSON)
            - max_words: 30                   also min_words, max_chars
            - similar_to: "reference answer"  shares most of its wording   (at_least: 0.5)
            - max_latency_ms: 2000            came back in time
            - judge: "Is polite"              a second model decides   (needs judge_model)
            - calls: book_court               asks for this tool   (with: { court: 3 } for what it passes; needs tools:)
            - calls_nothing: true             answers in words and calls no tool

            A case with 'turns:' is a conversation. Each turn is 'user:' or 'tool:', with its own checks.
            """);
        return 0;
    }

    private int Init()
    {
        var config = Resolve(ModelTargets.FileName);
        var suite = Resolve(Path.Combine("suites", "example.yaml"));
        foreach (var (path, content) in new[] { (config, Starter.Config), (suite, Starter.Suite) })
        {
            if (File.Exists(path))
            {
                output.WriteLine($"Kept {Path.GetRelativePath(workingDirectory, path)}");
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
            output.WriteLine($"Wrote {Path.GetRelativePath(workingDirectory, path)}");
        }
        output.WriteLine("Next: yardstick run suites/example.yaml --model local");
        return 0;
    }

    private void PrintCase(CaseResult result)
    {
        var (mark, tint) = result.Status switch
        {
            CaseStatus.Passed => ("✓", "32"),
            CaseStatus.Flaky => ("~", "33"),
            _ => ("✗", "31"),
        };
        var line = $"  {Paint(mark, tint)} {result.Id}";
        if (result.Status == CaseStatus.Flaky) line += $"  passed {result.Attempts.Count(attempt => attempt.Passed)} of {result.Attempts.Count} tries";
        output.WriteLine(line);
        if (result.Status == CaseStatus.Passed) return;

        var failed = result.Attempts.First(attempt => !attempt.Passed);
        if (failed.Error is not null)
        {
            output.WriteLine($"      {failed.Error}");
            return;
        }
        foreach (var check in failed.Checks.Where(check => !check.Passed))
        {
            output.WriteLine($"      {check.Check}" + (check.Detail is null ? "" : $" — {check.Detail}"));
        }
    }

    private int PrintComparison(RunComparison comparison)
    {
        output.WriteLine($"{comparison.Before.Model} → {comparison.After.Model}: {comparison.Before.Summary.Passed} → {comparison.After.Summary.Passed} of {comparison.After.Summary.Cases} pass");
        foreach (var (change, title, tint) in new[] { (Change.Broke, "Broke", "31"), (Change.Fixed, "Fixed", "32"), (Change.Added, "New", "33"), (Change.Removed, "Removed", "33") })
        {
            var cases = comparison.Cases.Where(item => item.Change == change).ToArray();
            if (cases.Length == 0) continue;
            output.WriteLine();
            output.WriteLine(Paint($"{title} ({cases.Length})", tint));
            foreach (var item in cases)
            {
                var why = change == Change.Broke ? item.After!.Attempts.SelectMany(attempt => attempt.Error is { } error ? [error] : attempt.Checks.Where(check => !check.Passed).Select(check => check.Check + (check.Detail is null ? "" : $" — {check.Detail}"))).FirstOrDefault() : null;
                output.WriteLine($"  {item.Id}" + (item.Reworded ? "  (reworded)" : "") + (why is null ? "" : $"\n      {why}"));
            }
        }
        if (comparison.Count(Change.Broke) + comparison.Count(Change.Fixed) == 0)
        {
            output.WriteLine("Nothing broke and nothing was fixed.");
        }
        if (comparison.LatencyRatio is > 1.25 or < 0.8)
        {
            output.WriteLine();
            output.WriteLine($"Typical answer: {comparison.Before.Summary.MedianLatencyMs:N0} ms → {comparison.After.Summary.MedianLatencyMs:N0} ms");
        }
        return comparison.HasRegressions ? 1 : 0;
    }

    private void WriteReport(string? path, RunResult run, RunResult? before, IReadOnlyDictionary<string, ModelTarget>? targets)
    {
        if (path is null) return;
        var full = Resolve(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, HtmlReport.Render(run, before, targets));
        output.WriteLine($"Wrote {Path.GetRelativePath(workingDirectory, full)}");
    }

    private static ModelTarget Find(IReadOnlyDictionary<string, ModelTarget> targets, string name) =>
        targets.TryGetValue(name, out var target) ? target : throw new SuiteException($"There is no model called '{name}' in {ModelTargets.FileName}. It has: {string.Join(", ", targets.Keys)}.");

    private string Resolve(string path) => Path.GetFullPath(path, workingDirectory);

    private string Paint(string text, string code) => colour ? $"\u001b[{code}m{text}\u001b[0m" : text;
}
