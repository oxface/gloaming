namespace Gloaming.Messaging.WorkflowDeploymentProof;

// Only Main sets the cut, from its own environment; in-process commands never pause.
internal sealed record SaveCut(bool PauseAfterSave);
