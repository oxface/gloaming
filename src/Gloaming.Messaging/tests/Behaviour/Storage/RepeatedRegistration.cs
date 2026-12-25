using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.StorageBehaviour;

// One rule for every registration method of a storage package: a second call throws, whether or not
// its arguments differ, names what is already registered and adds nothing.
public static class RepeatedRegistration
{
    public static void IsRefusedNaming<TNamed>(
        params Action<IServiceCollection, StorageTable>[] registrations
    )
    {
        var first = new StorageTable("billing", "first");
        foreach (var register in registrations)
        {
            var services = new ServiceCollection();
            register(services, first);
            var registered = services.ToArray();

            foreach (var repeated in new[] { new StorageTable("billing", "second"), first })
            {
                var refusal = Assert.Throws<InvalidOperationException>(() =>
                    register(services, repeated)
                );
                Assert.Contains(typeof(TNamed).FullName!, refusal.Message);
                Assert.Equal(registered, services);
            }
        }
    }
}
