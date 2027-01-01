using System.Data.Common;

namespace Gloaming.Messaging;

/// <summary>A transaction that an <see cref="IInboxTransactionSource{TStore}"/> began for one inbox
/// processing step, one release of due intents, one planning of a recurring generation or one batch of
/// retention.</summary>
/// <remarks>Disposing it without a commit rolls it back. The commit goes through this object rather
/// than <see cref="Transaction"/>, so a source that began the transaction through a framework,
/// such as an EF context, commits it through the same framework.</remarks>
public interface IInboxTransaction : IAsyncDisposable
{
    /// <summary>The database transaction that the step and its handler, the release, the planning or the
    /// deletion run in.</summary>
    DbTransaction Transaction { get; }

    /// <summary>Commits the transaction.</summary>
    /// <remarks>Takes no token: a commit cancelled in flight would leave its outcome unknown. A
    /// failure propagates unchanged; a lost response does not establish rollback.</remarks>
    /// <returns>A task that completes when the transaction has committed.</returns>
    Task CommitAsync();
}
