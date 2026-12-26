namespace Gloaming.EventSourcing.EntityFrameworkCore;

// Only what shapes the header, because event row types with other options may share it. A new
// option that shapes the header belongs here too.
internal sealed record StreamRows(string Table, string? Schema, string Key);
