using System.Diagnostics;
using Microsoft.Data.SqlClient;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// Acts before SqlClient sends a chosen command, by the diagnostic events that the driver writes. The
// action can read the command or change it.
internal sealed class BeforeCommand
    : IObserver<DiagnosticListener>,
        IObserver<KeyValuePair<string, object?>>,
        IDisposable
{
    private readonly Func<SqlCommand, bool> _chosen;
    private readonly Action<SqlCommand> _act;
    private readonly IDisposable _listeners;

    // The driver has several listeners of the one name.
    private readonly List<IDisposable> _events = [];

    public BeforeCommand(Func<SqlCommand, bool> chosen, Action<SqlCommand> act)
    {
        _chosen = chosen;
        _act = act;
        _listeners = DiagnosticListener.AllListeners.Subscribe(this);
    }

    public int Count { get; private set; }

    public void OnNext(DiagnosticListener value)
    {
        if (value.Name == "SqlClientDiagnosticListener")
            _events.Add(value.Subscribe(this));
    }

    public void OnNext(KeyValuePair<string, object?> value)
    {
        if (
            value.Key != "Microsoft.Data.SqlClient.WriteCommandBefore"
            || value.Value?.GetType().GetProperty("Command")?.GetValue(value.Value)
                is not SqlCommand command
            || !_chosen(command)
        )
            return;

        Count++;
        _act(command);
    }

    public void OnCompleted() { }

    public void OnError(Exception error) { }

    public void Dispose()
    {
        _listeners.Dispose();
        foreach (var events in _events)
            events.Dispose();
    }
}
