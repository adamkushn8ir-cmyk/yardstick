using Yardstick.Models;

namespace Yardstick.Checks;

/// <summary>One thing an answer has to get right.</summary>
public interface ICheck
{
    /// <summary>The check in a few words, as shown in results: <c>contains "9am"</c>.</summary>
    string Description { get; }

    ValueTask<CheckOutcome> EvaluateAsync(CheckContext context, CancellationToken cancellation);
}

/// <param name="Detail">Why it failed, in terms of the answer. Empty when it passed.</param>
public sealed record CheckOutcome(bool Passed, string? Detail = null)
{
    public static readonly CheckOutcome Pass = new(true);
    public static CheckOutcome Fail(string detail) => new(false, detail);
}

/// <param name="Question">The last thing the model was asked.</param>
/// <param name="Judge">A second model that grades answers, for checks that need one.</param>
public sealed record CheckContext(string Question, ModelAnswer Answer, IModelClient? Judge);

/// <summary>A check that only needs the answer itself.</summary>
public abstract class TextCheck : ICheck
{
    public abstract string Description { get; }

    protected abstract CheckOutcome Evaluate(string answer);

    public ValueTask<CheckOutcome> EvaluateAsync(CheckContext context, CancellationToken cancellation) => new(Evaluate(context.Answer.Text));
}
