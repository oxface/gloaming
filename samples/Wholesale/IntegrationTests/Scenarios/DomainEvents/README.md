# Draft submission with a required allowance reaction

This scenario submits Sales drafts against a customer allowance. Submitting a draft raises
`DraftSubmitted`, and the Sales `ReserveCustomerAllowance` reaction reserves the total during
the same save. Gloaming supplies the local dispatch
([Gloaming.EventReactions](../../../../../src/Gloaming.EventReactions/README.md)) and the save
coordinator that runs it.

[`DomainEventComposition`](DomainEventComposition.cs) registers scoped tenant and actor
accessors, the Sales and Inventory databases, `AddInventoryQueries`, `AddCustomerProfiles`,
`AddDraftOrderCommands` and `AddDraftOrderQueries`. `CreateScope` uses an Organization (`wholesale-alpha` by default) and the human actor `draft-demo-human`.
`SetupAsync` applies migrations and stages the Sales and Inventory demo seeds.

`Request` builds a one-line draft, and the fixed IDs name the two drafts and their line.

`IDraftOrderCommands` commits itself and returns a rejection as a result. The tests instead stage
drafts through the module's internal `DraftOrderStaging`, which leaves the save and commit to them.

[`ReactionTests`](../../Reactions/ReactionTests.cs) and its partial classes use the composition. [`DomainTests`](../../Reactions/DomainTests.cs) uses `Request` and the IDs.
