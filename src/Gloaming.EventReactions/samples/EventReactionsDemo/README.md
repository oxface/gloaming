# Immutable-model reaction example

One package-free quote model and one native EF consumer demonstrate explicitly staged local
facts and an ordered bounded reaction cascade. Domain code needs no Gloaming marker interface
or base class. The consumer selects its scoped sink and handlers, owns native saving and
commits the quote, allowance, receipt and allocation together.

```bash
export DOMAIN_EVENTS_ASSESSMENT_CONNECTION_STRING='<fresh disposable PostgreSQL connection string>'
dotnet run --project src/Gloaming.EventReactions/samples/EventReactionsDemo/Consumer/EventReactionsDemo.csproj
```

[ReactionExample](Consumer/ReactionExample.cs) explicitly migrates/seeds the mapped module,
accepts one quote and saves/commits its local effects. The expected result is `reserved=60,
receipt=1, allocation=1`. This finite fixture requires fresh storage; it is not an application
bootstrap service. The allowance ceiling and quote rules are consumer policy.

The [model](Model/MappedQuote.cs) has no project, package or framework references.
[MappedQuoteCommands](Consumer/MappedQuoteCommands.cs) uses an explicitly selected operation
sink; [registration](Consumer/MappedQuotesRegistration.cs) declares the reactions and installs
native EF capability composition. Saving is the caller's explicit consistency boundary.

The library's [native EF tests](../../tests/EventReactions.Tests/EntityFrameworkCore) own the
alternate [direct-source context](../../tests/EventReactions.Tests/EntityFrameworkCore/DirectOrders.cs)
with its consumer-owned base and registration, plus native save, deletion, ordering,
bounded-cascade, cancellation and failed-save recovery proofs. Wholesale owns the consumer
composition with ownership and outbox roles. This executable references neither the test
fixtures nor Persistence/Messaging. See [current guarantees and limits](../../docs/local-dispatch.md)
for supported collection, acknowledgement, transaction and retry obligations.
