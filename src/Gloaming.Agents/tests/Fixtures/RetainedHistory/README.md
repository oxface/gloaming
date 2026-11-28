# Retained native history reader

`RetainedNativeHistory.json` was captured on 28 November 2026 using the exact consumed
`1.0.0-local.1793799717115.g3b793e78` archives and MAF 1.26.0 / EF 10.0.13. It contains
an original serialized native agent session and two actual immutable EF history rows:
the referenced original head and a later abandoned branch. It is a new library-owned
historical-writer fixture; consuming applications retain their own checkpoint fixtures.
Its captured SHA-256 is `758d35076e443fe6646a7a1b300bd523d1e3b1ebf07b2dbfd5e25ca44fec814a`.

The reader inserts those retained rows, restores the old native session with the selected
current packages, reads the original message history, appends one new branch to the exact
selected head and rejects a foreign-partition reference before making a provider call.
The package profile compiles this consumer outside the checkout and repeats locked restore.
This proves the retained payload/session shape under the documented provider/version pair,
not every historical native message or arbitrary MAF format.

Ordinary tests never regenerate this baseline. Preserve its bytes and review any additional
writer format as a separately retained fixture. The original producer source, lock and logs
are retained as local capture evidence; executing the reader requires only this committed
fixture and the selected packages. See the [owning suite](../../AgentPersistenceTests/AgentPersistenceTests.csproj)
and [package proof](../../../../../eng/release/README.md#native-agent-persistence).
