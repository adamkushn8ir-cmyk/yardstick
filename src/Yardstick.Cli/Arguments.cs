using Yardstick.Suites;

namespace Yardstick.Cli;

/// <summary>Splits a command line into the things named by position and the things named with <c>--</c>.</summary>
public sealed class Arguments
{
    private static readonly HashSet<string> Flags = ["no-cache"];

    private readonly List<string> _positional = [];
    private readonly List<(string Name, string Value)> _options = [];
    private readonly HashSet<string> _flags = [];

    public Arguments(ReadOnlySpan<string> args)
    {
        for (var index = 0; index < args.Length; index++)
        {
            if (!args[index].StartsWith("--", StringComparison.Ordinal))
            {
                _positional.Add(args[index]);
                continue;
            }
            var name = args[index][2..];
            if (Flags.Contains(name)) _flags.Add(name);
            else if (index + 1 < args.Length) _options.Add((name, args[++index]));
            else throw new SuiteException($"--{name} needs a value.");
        }
    }

    /// <summary>Everything given by position, in order.</summary>
    public IReadOnlyList<string> Positionals => _positional;

    public string Positional(int index, string what) => index < _positional.Count ? _positional[index] : throw new SuiteException($"This command needs {what}.");
    public string? Option(string name) => _options.LastOrDefault(option => option.Name == name).Value;
    public IReadOnlyList<string> Options(string name) => [.. _options.Where(option => option.Name == name).Select(option => option.Value)];
    public bool Flag(string name) => _flags.Contains(name);
    public int? Whole(string name) => Option(name) is { } value ? int.TryParse(value, out var number) ? number : throw new SuiteException($"--{name} should be a whole number.") : null;
}
