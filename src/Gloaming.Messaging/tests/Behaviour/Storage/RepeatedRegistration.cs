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
        foreach (var register in registrations)
            OtherIsRefusedNaming<TNamed>(register, register);
    }

    // For a method whose type arguments can differ too.
    public static void OtherIsRefusedNaming<TNamed>(
        Action<IServiceCollection, StorageTable> register,
        Action<IServiceCollection, StorageTable> registerOther
    )
    {
        var first = new StorageTable("billing", "first");
        var services = new ServiceCollection();
        register(services, first);
        var registered = services.ToArray();

        foreach (var repeated in new[] { new StorageTable("billing", "second"), first })
        {
            var refusal = Assert.Throws<InvalidOperationException>(() =>
                registerOther(services, repeated)
            );
            Assert.Contains(typeof(TNamed).FullName!, refusal.Message);
            Assert.Equal(registered, services);
        }
    }

    // The other way round for a method that constructs its object first: a repeat whose table is
    // invalid too is refused for the table.
    public static void WithAnInvalidTableIsRefusedForTheTable(
        Action<IServiceCollection, StorageTable> register,
        params StorageTable?[] invalid
    )
    {
        var services = new ServiceCollection();
        register(services, new StorageTable("billing", "first"));
        var registered = services.ToArray();

        foreach (var table in invalid)
        {
            var refusal = Assert.ThrowsAny<ArgumentException>(() => register(services, table!));
            Assert.Equal("table", refusal.ParamName);
            Assert.Equal(registered, services);
        }
    }
}
