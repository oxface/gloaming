# Receipt consumer process

A finite test-owned consumer of the public receipt implementation. Its native context owns the
`deployment.logical_actions` table and its business effect table, independently of Sales and
Messaging. It writes and reads its result format 2 and rejects unknown formats without executing;
no feature guesses whether changed input means the same intent.

Finite setup creates a disposable native schema. Test-only barriers pause before/after commit so
the parent can kill its own child and prove recovery in another process. The parent also holds
the frozen V1 advisory-lock vector through native SQL while this process waits on it.
The owning [suite](../../CommandReceipts.IntegrationTests/DeploymentTests.cs) drives every case.
No runtime host, broker or automatic infrastructure lifecycle is
extracted from this fixture.
