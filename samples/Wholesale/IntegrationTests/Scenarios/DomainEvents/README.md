# Draft submission with a required allowance reaction

This scenario submits Sales drafts against a customer allowance. Submitting a draft raises
`DraftSubmitted`, and the Sales `ReserveCustomerAllowance` reaction reserves the total during
the same save. Gloaming supplies the local dispatch
([Gloaming.EventReactions](../../../../../src/Gloaming.EventReactions/README.md)) and the save
coordinator that runs it.

[`DomainEventComposition`](DomainEventComposition.cs) registers scoped tenant and actor
accessors, the Sales and Inventory databases, `AddInventoryQueries`, `AddCustomerProfiles`,
`AddDraftOrderCommands`, `AddDraftOrderQueries` and `AddCustomerOrderAllowances`. `CreateScope`
uses an Organization (`wholesale-alpha` by default) and the human actor `draft-demo-human`.
`SetupAsync` applies migrations and stages the Sales and Inventory demo seeds.

[`DomainEventJourney`](DomainEventJourney.cs) opens a 100 EUR allowance and creates drafts of
40 and 70 EUR. It submits the first draft. Submitting the second makes `SaveChangesAsync` throw
`OrderAllowanceExceededException` for 110, and the journey rolls back. In a fresh scope it
changes the second draft to 50, saves, submits and saves again in one transaction. The allowance
ends with 90 reserved at version 3. `Request` and the fixed IDs are reused by the tests.

[`ReactionTests`](../../Reactions/ReactionTests.cs) runs the journey, and its partial classes
use the composition. [`DomainTests`](../../Reactions/DomainTests.cs) uses `Request` and the IDs.
