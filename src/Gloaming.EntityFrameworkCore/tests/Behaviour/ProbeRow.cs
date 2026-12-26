namespace Gloaming.EntityFrameworkCore.Behaviour;

// A consumer row.
public sealed class ProbeRow
{
    public Guid Id { get; set; }
    public string Name { get; set; } = null!;
}
