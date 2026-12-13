namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>
/// One required stream, event and inline-state association that
/// <see cref="RequiredInlineStateExtensions.ConfigureRequiredInlineState{TStream, TStoredEvent, TState}"/>
/// records as named string annotations on the inline-state entity type. Entity types are named
/// because the runtime model holds different metadata objects than the model being built.
/// </summary>
/// <param name="Family">The stable stream discriminator that selects the association.</param>
/// <param name="Stream">The stream header entity type name.</param>
/// <param name="Events">The stored event envelope entity type name.</param>
/// <param name="State">The required inline-state entity type name.</param>
internal sealed record RequiredInlineStateRegistration(
    string Family,
    string Stream,
    string Events,
    string State
);
