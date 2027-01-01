using System.Collections;

namespace Gloaming.Messaging.Tests;

// A list of two that breaks after its first item is read.
internal sealed class BrokenList<T>(T first, Exception fault) : IReadOnlyList<T>
{
    public int Count => 2;

    public T this[int index] => index == 0 ? first : throw fault;

    public IEnumerator<T> GetEnumerator()
    {
        yield return first;
        throw fault;
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
