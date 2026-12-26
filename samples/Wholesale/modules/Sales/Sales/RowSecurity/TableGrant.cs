namespace Gloaming.Samples.Wholesale.Sales.RowSecurity;

/// <summary>One privilege a restricted login holds on one table: table-wide when no columns
/// are named, otherwise on the named columns only. <paramref name="Table"/> is
/// <c>schema.table</c>.</summary>
public sealed record TableGrant(string Table, string Privilege, params string[] Columns);
