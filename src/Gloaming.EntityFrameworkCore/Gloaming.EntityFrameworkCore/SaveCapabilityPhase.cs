namespace Gloaming.EntityFrameworkCore;

/// <summary>Selects preparation before change detection or validation before native saving.</summary>
public enum SaveCapabilityPhase
{
    /// <summary>
    /// Runs selected preparation before the save coordinator's change-detection pass, which runs
    /// only when a Validate binding is selected and automatic detection is on.
    /// </summary>
    Prepare = 1,

    /// <summary>
    /// Checks the native proposal before EF executes the save: the detected one with automatic
    /// detection on, otherwise the states the tracker holds.
    /// </summary>
    Validate = 2,
}
