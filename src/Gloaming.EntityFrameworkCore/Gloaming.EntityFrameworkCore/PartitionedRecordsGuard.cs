using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EntityFrameworkCore;

internal sealed class PartitionedRecordsGuard<TContext>(Func<TContext, string> partitionKey)
    : ISaveCapability<TContext>
    where TContext : DbContext
{
    public string Key => PartitionedRecords.CapabilityKey;

    public SaveCapabilityPhase Phase => SaveCapabilityPhase.Validate;

    public void Run(TContext context) =>
        PartitionedRecords.ValidateTracked(context, () => partitionKey(context));
}
