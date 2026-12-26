namespace Gloaming.EntityFrameworkCore;

/// <summary>When a save capability runs in a save.</summary>
public enum SaveCapabilityPhase
{
    /// <summary>Runs before the save coordinator detects changes.</summary>
    /// <remarks>The coordinator detects changes only when the model declares a
    /// <see cref="Validate"/> capability and automatic detection is on.</remarks>
    Prepare = 1,

    /// <summary>Checks the changes before EF executes the save.</summary>
    /// <remarks>With automatic detection on, the capability sees the detected changes, otherwise
    /// the states that the tracker holds.</remarks>
    Validate = 2,
}
