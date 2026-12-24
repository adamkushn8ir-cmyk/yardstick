using Yardstick.Running;

namespace Yardstick.Comparing;

public enum Change
{
    /// <summary>Passed before, does not now.</summary>
    Broke,

    /// <summary>Did not pass before, does now.</summary>
    Fixed,
    StillPassing,
    StillFailing,

    /// <summary>Only in the newer run.</summary>
    Added,

    /// <summary>Only in the older run.</summary>
    Removed,
}

/// <param name="Reworded">The case's prompt or checks differ between the runs, so its result is not a like-for-like comparison.</param>
public sealed record CaseChange(string Id, Change Change, CaseResult? Before, CaseResult? After, bool Reworded);

/// <summary>What is different between two runs, case by case.</summary>
public sealed record RunComparison(RunResult Before, RunResult After, IReadOnlyList<CaseChange> Cases)
{
    public int Count(Change change) => Cases.Count(testCase => testCase.Change == change);

    /// <summary>True when something that used to pass no longer does. This is what fails a build.</summary>
    public bool HasRegressions => Count(Change.Broke) > 0;

    public double LatencyRatio => Before.Summary.MedianLatencyMs > 0 ? After.Summary.MedianLatencyMs / Before.Summary.MedianLatencyMs : 1;

    public static RunComparison Of(RunResult before, RunResult after)
    {
        var earlier = before.Cases.ToDictionary(testCase => testCase.Id, StringComparer.Ordinal);
        var changes = new List<CaseChange>();

        foreach (var now in after.Cases)
        {
            if (!earlier.Remove(now.Id, out var then))
            {
                changes.Add(new CaseChange(now.Id, Change.Added, null, now, false));
                continue;
            }
            // A case that only sometimes passes does not count as passing: it cannot be relied on.
            var passedThen = then.Status == CaseStatus.Passed;
            var passesNow = now.Status == CaseStatus.Passed;
            var change = (passedThen, passesNow) switch
            {
                (true, false) => Change.Broke,
                (false, true) => Change.Fixed,
                (true, true) => Change.StillPassing,
                _ => Change.StillFailing,
            };
            changes.Add(new CaseChange(now.Id, change, then, now, then.Fingerprint != now.Fingerprint));
        }
        changes.AddRange(earlier.Values.Select(then => new CaseChange(then.Id, Change.Removed, then, null, false)));

        // What needs looking at comes first.
        return new RunComparison(before, after, [.. changes.OrderBy(change => change.Change).ThenBy(change => change.Id, StringComparer.Ordinal)]);
    }
}
