namespace Gloaming.StorageVerification.SqlServer;

// A name in the text of a check or an index filter, and where the text has it, brackets included.
internal readonly record struct StoredName(string Name, int Index, int Length);
