using Microsoft.Agents.AI.Workflows;

namespace Gloaming.Agents.Workflows;

/// <summary>Reads an output of a value type from the events of a turn.</summary>
/// <remarks>
/// A class of its own, because one class can't declare two methods that differ only in the
/// constraint of a type parameter. You call both as <c>events.Output&lt;TOutput&gt;()</c>.
/// </remarks>
public static class WorkflowEventListValueExtensions
{
    /// <summary>Returns the output of one value type that the turn yielded.</summary>
    /// <remarks>
    /// The result is nullable, so that no output differs from an output with the default value. Name
    /// the type itself: <c>Output&lt;int&gt;()</c> returns an <c>int?</c>, and
    /// <c>Output&lt;int?&gt;()</c> does not compile.
    /// Read several outputs of one type from the <see cref="WorkflowOutputEvent"/>s.
    /// </remarks>
    /// <typeparam name="TOutput">The type of the output.</typeparam>
    /// <param name="events">All events that the turn returned, in order.</param>
    /// <returns>
    /// The output, or <see langword="null"/> when the turn yielded none of this type.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="events"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The turn yielded several outputs of this
    /// type.</exception>
    public static TOutput? Output<TOutput>(this IReadOnlyList<WorkflowEvent> events)
        where TOutput : struct =>
        WorkflowEventListExtensions.AtMostOneOutput<TOutput>(events) is [var output]
            ? output
            : null;
}
