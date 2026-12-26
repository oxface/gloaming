namespace Gloaming.EventSourcing.EntityFrameworkCore;

// A record compares every option, a new one too.
internal sealed record EventRows(
    Type Stream,
    EventSourcingStorageOptions Options,
    string Key,
    string StreamKey
);
