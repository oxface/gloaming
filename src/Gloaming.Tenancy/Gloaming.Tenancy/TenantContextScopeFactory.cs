using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Tenancy;

internal sealed class TenantContextScopeFactory(IServiceScopeFactory scopes, TenantContext context)
    : IServiceScopeFactory
{
    public IServiceScope CreateScope()
    {
        var scope = scopes.CreateScope();
        try
        {
            scope
                .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
                .Initialize(context);
            return scope;
        }
        catch (Exception failure)
        {
            // The caller never gets this scope, so nobody else can dispose it.
            try
            {
                scope.Dispose();
            }
            catch (Exception cleanup)
            {
                throw new AggregateException(failure, cleanup);
            }

            throw;
        }
    }
}
