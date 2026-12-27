namespace Gloaming.Messaging;

/// <summary>Which routes a dispatcher claims: <see cref="Every"/> route, or <see cref="Only"/> the
/// named ones.</summary>
public abstract record OutboxRoutes
{
    private protected OutboxRoutes() { }

    /// <summary>Claims the messages of every route.</summary>
    public sealed record Every : OutboxRoutes;

    /// <summary>Claims only the messages whose route key is one of the named keys, compared
    /// exactly.</summary>
    public sealed record Only : OutboxRoutes
    {
        /// <summary>Checks the keys and copies them, so a later change to
        /// <paramref name="routeKeys"/> doesn't change the selection.</summary>
        /// <param name="routeKeys">At least one key, each admitted by
        /// <see cref="MessagingStorageRules.AdmitKey"/>.</param>
        /// <exception cref="ArgumentException">There is no key, because a list that came out empty by
        /// mistake must not select anything, or a key is null or refused.</exception>
        public Only(IEnumerable<string> routeKeys)
        {
            ArgumentNullException.ThrowIfNull(routeKeys);

            string[] keys = [.. routeKeys];
            if (keys.Length == 0)
                throw new ArgumentException(
                    "Name at least one route key, or select every route.",
                    nameof(routeKeys)
                );

            foreach (string? key in keys)
            {
                if (key is null)
                    throw new ArgumentException(
                        "A route selection cannot contain a null key.",
                        nameof(routeKeys)
                    );

                MessagingStorageRules.AdmitKey(key, nameof(routeKeys));
            }

            RouteKeys = Array.AsReadOnly(keys);
        }

        /// <summary>The selected route keys, at least one.</summary>
        public IReadOnlyList<string> RouteKeys { get; }
    }
}
