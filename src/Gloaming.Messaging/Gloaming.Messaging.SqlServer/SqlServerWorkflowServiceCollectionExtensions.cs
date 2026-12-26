using Gloaming.StorageVerification.StorageAuthoring;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.SqlServer;

/// <summary>Optional registration of SQL Server workflows.</summary>
/// <remarks>The method binds an object that can also be constructed directly, and records its table
/// under <c>TStore</c> for <c>VerifyGloamingStorageAsync</c>; it starts no worker and creates no
/// table.</remarks>
public static class SqlServerWorkflowServiceCollectionExtensions
{
    /// <summary>Registers scoped <see cref="IWorkflow{TStart, TState}"/> for one definition and
    /// workflow table.</summary>
    /// <remarks>Each workflow resolves the module's <see cref="IOutbox{TStore}"/>, which stores its
    /// requests. Definitions of one module can share a table; each needs its own workflow
    /// type.</remarks>
    /// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
    /// <typeparam name="TStart">The input that starts a workflow.</typeparam>
    /// <typeparam name="TState">The consumer's state.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="table">The workflow table.</param>
    /// <param name="definition">The definition whose methods run.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 characters.</exception>
    /// <exception cref="InvalidOperationException">A workflow is already registered for
    /// <typeparamref name="TStart"/> and <typeparamref name="TState"/>.</exception>
    public static IServiceCollection AddSqlServerWorkflow<TStore, TStart, TState>(
        this IServiceCollection services,
        StorageTable table,
        WorkflowDefinition<TStart, TState> definition
    )
        where TStart : class
        where TState : class
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(definition);

        _ = SqlServerSql.Quote(table);
        MessagingStorageRules.AdmitRegistration<IWorkflow<TStart, TState>>(services);
        services.AddKeyedSingleton<IStorageVerification>(
            typeof(TStore),
            SqlServerMessagingTables.Workflow(table)
        );

        services.AddScoped<IWorkflow<TStart, TState>>(provider => new SqlServerWorkflow<
            TStore,
            TStart,
            TState
        >(table, provider.GetRequiredService<IOutbox<TStore>>(), definition));
        return services;
    }
}
