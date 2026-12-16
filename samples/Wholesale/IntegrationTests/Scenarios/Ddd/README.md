# Sales profile setup

[`DddComposition`](DddComposition.cs) registers `TimeProvider.System`, scoped tenant and actor
accessors, `AddSalesDatabase` and `AddCustomerProfiles`. `CreateScope` uses the
`wholesale-alpha` Organization and the human actor `ddd-demo-human`. These identities grant no
permissions.

[`ConsumerTests`](../../Domain/ConsumerTests.cs) uses it to protect Sales profile decisions and
their persistence. The HTTP [profile tests](../../Api/ProfileTests.cs) cover profile edits
through the Api.
