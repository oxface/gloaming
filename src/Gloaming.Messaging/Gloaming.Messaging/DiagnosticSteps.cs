using System.Runtime.ExceptionServices;

namespace Gloaming.Messaging;

// The steps of one operation that call the host's logger or a telemetry listener, which can throw.
// A fault waits here until every outcome is recorded. An operation that commits its outcomes then
// throws the first one and drops the others. One whose caller commits logs each, and drops what the
// logger throws at that.
internal sealed class DiagnosticSteps
{
    private readonly List<ExceptionDispatchInfo> _faults = [];

    // A copy, so that logging a fault is a step too.
    public IReadOnlyList<Exception> Faults => [.. _faults.Select(fault => fault.SourceException)];

    public void Run(Action step)
    {
        try
        {
            step();
        }
        catch (Exception fault)
        {
            _faults.Add(ExceptionDispatchInfo.Capture(fault));
        }
    }

    public void ThrowFirstFault()
    {
        if (_faults is [var first, ..])
            first.Throw();
    }
}
