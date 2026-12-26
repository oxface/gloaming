namespace Gloaming.Tenancy.Behaviour;

internal sealed class ConnectionNotOpenedException()
    : Exception("The save passed the save coordinator; a model-only proof opens no connection.");
