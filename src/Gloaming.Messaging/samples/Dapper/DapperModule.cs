namespace Gloaming.Samples.Messaging.Dapper;

// The store key: a marker type the module declares. Gloaming never resolves it; it only names
// this module's outbox and inbox. No DbContext exists in this sample.
public sealed class DapperModule;
