using System.Reflection;
using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Tenancy.EntityFrameworkCore;

/// <summary>Registers the tenant ownership save guard with dependency injection.</summary>
public static class TenantOwnershipServiceCollectionExtensions
{
    /// <summary>Registers the ownership save guard for one context and installs the save
    /// coordinator that runs it.</summary>
    /// <remarks>
    /// <para>A save checks each tenant-owned write against the operation tenant that the entity's
    /// ownership filter reads: the context member the filter compares the owner with, read on the
    /// saving context, whatever its accessibility. The key type is each ownership property's CLR
    /// type. A write that breaks a rule fails the save with
    /// <see cref="TenantOwnershipException"/>.</para>
    /// <para>The coordinator is installed on the options that EF's dependency injection builds for
    /// <typeparamref name="TContext"/>. Options built elsewhere need
    /// <c>UseGloamingSaveCoordinator</c>; without it their saves are not checked.</para>
    /// <para>A repeated registration for a context is ignored.</para>
    /// </remarks>
    /// <typeparam name="TContext">The saving context.</typeparam>
    /// <param name="services">The application's service collection.</param>
    /// <returns><paramref name="services"/>, for chaining.</returns>
    public static IServiceCollection AddTenantOwnershipSaveGuard<TContext>(
        this IServiceCollection services
    )
        where TContext : DbContext =>
        services.AddSaveCapability<TContext, OwnershipGuard<TContext>>();
}
