namespace Gloaming.Messaging;

// The table that the roles of one family, "outbox" or "inbox", have in one service collection. It is
// a keyed service under the type of the store key.
internal sealed record StoreTable(string Family, StorageTable Table);
