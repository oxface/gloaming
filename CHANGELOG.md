# Changelog

## [0.6.0](https://github.com/oxface/gloaming/compare/gloaming-v0.5.0...gloaming-v0.6.0) (2027-01-02)


### ⚠ BREAKING CHANGES

* **eventsourcing:** add the version check to an installed PostgreSQL event feed, and leave no gap in a stream if you write events with your own code or SQL. See "Stream versions in the PostgreSQL event feed" in docs/upgrading.md.
* **event-reactions:** call HasEventReactions in the model of each context with event reactions. See "Event reactions without their declaration" in docs/upgrading.md.

### Features

* **agents:** delete old agent history and checkpoints ([b9bd2ec](https://github.com/oxface/gloaming/commit/b9bd2ec60b5e8cda918a41a891bcfca8307eb767))
* **eventsourcing:** recognize SQL Server unique violations and PostgreSQL transient failures ([de0e8b3](https://github.com/oxface/gloaming/commit/de0e8b375ed42cd153839e92ff7ed3dd92c23ab6)), refs [#851](https://github.com/oxface/gloaming/issues/851)


### Bug Fixes

* **event-reactions:** refuse a save when the model lacks HasEventReactions ([b7c0745](https://github.com/oxface/gloaming/commit/b7c0745cd1b7318924b247a3ab94259f307befb8))
* **eventsourcing:** refuse a gap in a stream in the PostgreSQL feed ([9d26d5e](https://github.com/oxface/gloaming/commit/9d26d5ecf293fef2db790b535bbca8c1cc47a13a)), refs [#857](https://github.com/oxface/gloaming/issues/857)

## [0.5.0](https://github.com/oxface/gloaming/compare/gloaming-v0.4.0...gloaming-v0.5.0) (2027-01-02)


### ⚠ BREAKING CHANGES

* **storage-verification:** before you run the storage verification, validate a NOT NULL constraint that is NOT VALID and give an own column with a NOT NULL domain a default on PostgreSQL, and recreate a contribution table with a deferred foreign key on SQLite, because it now reports them. See "Storage verification" in docs/upgrading.md.
* **eventsourcing:** catch the driver's exception or DbException, not RetryLimitExceededException, when a regeneration, a projection turn or an activation can't begin its transaction on a context with a retrying execution strategy, and OperationCanceledException when you cancel one during its setup. See "Projections, regeneration and retrying execution strategies" in docs/upgrading.md.
* **messaging:** configure the context of a hosted inbox worker without a retrying execution strategy, also where UseAzureSql or Aspire's AddNpgsqlDbContext turns it on by default, because the host no longer starts with one. See "Inbox workers and retrying execution strategies" in docs/upgrading.md.
* **tenancy:** write exactly the tenant's key to tables selected with HasRlsPolicy, and if an interceptor of yours sets it, register all save guards, AddPostgresTenantRls and AddEventReactions after AddDbContext. See "Keys under row security" in docs/upgrading.md.
* **messaging:** change ix_dead_letters on every SQL Server inbox table, as "The inbox table on SQL Server" in docs/upgrading.md says
* **agents:** pass an input that the workflow accepts when it starts with a request port or a sub-workflow, because one that the start check refuses now throws ArgumentException. See "Agent workflow turns" in docs/upgrading.md.
* **agents:** pass the checkpoint store to NativeWorkflowExecution.StartAsync and ResumeAsync instead of a CheckpointManager, and the options of the removed Checkpoints as serializerOptions. See "Agent workflow turns" in docs/upgrading.md.
* **messaging:** name the store's own outbox table when you register due intents; for a separate outbox, register them under its store key. See "Messaging registration" in docs/upgrading.md.
* **messaging:** name one table in all outbox registrations of a store key, and one in all its inbox registrations; register a second table under a second store key. See "Messaging registration" in docs/upgrading.md.
* **messaging:** in an outbox failure policy that matches a database driver's exception, also read the InnerException of a TimeoutException. See "Outbox failure policies" in docs/upgrading.md.

### Features

* **agents:** open history, checkpoints and transcripts from registered services ([172dc2e](https://github.com/oxface/gloaming/commit/172dc2e947f1a13d456dfd8c2cc925ce6481d786)), refs [#909](https://github.com/oxface/gloaming/issues/909)
* **agents:** read the pending request or the output from the events of a workflow turn ([5ff1bbc](https://github.com/oxface/gloaming/commit/5ff1bbc1e6028080a238cb0c0a53b811efd0dcc0)), refs [#907](https://github.com/oxface/gloaming/issues/907)
* **auditing:** register audit staging and its save guard in one call ([a3a3631](https://github.com/oxface/gloaming/commit/a3a36311ba978362356521f53cd4c8cb08d243da))
* **conversations:** never use a sequence again after its entry was removed ([c944b15](https://github.com/oxface/gloaming/commit/c944b1586f66c64471b9ece8f246d1a0450ad3f8))
* **conversations:** read a transcript backwards and as a whole ([1b0defc](https://github.com/oxface/gloaming/commit/1b0defcf4eeca5828d06597d096f557381d61e73))
* **conversations:** remove old transcript entries in batches ([87731f2](https://github.com/oxface/gloaming/commit/87731f2e4a3872f50e128adad65b0d4638ab2f1d)), refs [#870](https://github.com/oxface/gloaming/issues/870)
* **efcore:** verify that a context runs the save capabilities its model declares ([9fc3bc9](https://github.com/oxface/gloaming/commit/9fc3bc95bbc0bb37b9758d92963eec8206ec389a)), refs [#908](https://github.com/oxface/gloaming/issues/908)
* **eventsourcing:** read a part of a stream's history ([dad8c27](https://github.com/oxface/gloaming/commit/dad8c27b7051e7ec42b9085ade686a436a6717c7)), refs [#951](https://github.com/oxface/gloaming/issues/951)
* **eventsourcing:** regenerate and project on a context that retries ([#954](https://github.com/oxface/gloaming/issues/954)) ([3b8e1a0](https://github.com/oxface/gloaming/commit/3b8e1a0b0b0000c071c08d997225d62e6a7637e5))
* **messaging:** add contribution sets on SQL Server ([db6126d](https://github.com/oxface/gloaming/commit/db6126dfe73825d0ced30dd266fe01f92f781678)), refs [#896](https://github.com/oxface/gloaming/issues/896)
* **messaging:** add due intents on SQL Server ([#903](https://github.com/oxface/gloaming/issues/903)) ([1afcf6c](https://github.com/oxface/gloaming/commit/1afcf6c6bcf1bd4721eb859cba99c3b27f4ea4f8))
* **messaging:** add recurring intents on SQL Server ([17e547e](https://github.com/oxface/gloaming/commit/17e547ecdf67dbc671eba811cf7504847debd57c)), refs [#895](https://github.com/oxface/gloaming/issues/895)
* **messaging:** count inbox and due-intent backlogs, and name no database ([#925](https://github.com/oxface/gloaming/issues/925)) ([c9bbef0](https://github.com/oxface/gloaming/commit/c9bbef0e131e57b20b9075bcf821b37af42e2e7b))
* **messaging:** delete completed workflows by age ([378a05f](https://github.com/oxface/gloaming/commit/378a05f4305fa840b2bf2703e9990249cd5140b9))
* **messaging:** delete finished rows in hosted retention workers ([d8bb2a1](https://github.com/oxface/gloaming/commit/d8bb2a12918cbfd9402fbf3beafe5c7dc16f8053))
* **messaging:** discard a dead letter ([dcff879](https://github.com/oxface/gloaming/commit/dcff879dba33d6343e75036428ff7e65148f7636))
* **messaging:** plan recurring intents in a hosted worker ([6fd957a](https://github.com/oxface/gloaming/commit/6fd957a0db751f88bc62f5b2522fb2cae9ee53e8))
* **messaging:** release due intents in a hosted worker ([dd9f4a8](https://github.com/oxface/gloaming/commit/dd9f4a88f0027eca97fc1f17f8da346f2fb03b6b))
* **storage-verification:** report three weak constraints and an old compatibility level ([ce41d81](https://github.com/oxface/gloaming/commit/ce41d8145d14b992dd5e265fd756464ff9e67604))
* **tenancy:** compare the key of a saved row with the tenant before row security does ([94cf5d7](https://github.com/oxface/gloaming/commit/94cf5d775fba62694286ad1203603cc542c3d7b3))
* **tenancy:** make a scope factory whose scopes start with one tenant ([0bb532d](https://github.com/oxface/gloaming/commit/0bb532d0ec446a9f3700de3af8350b8fc28fa5a8))
* **tenancy:** register a tenantless lane for the one storage verification ([d9391f4](https://github.com/oxface/gloaming/commit/d9391f4ab6ee8bac1e13d75b5746322558a6f8dc)), refs [#856](https://github.com/oxface/gloaming/issues/856)


### Bug Fixes

* **agents:** fail a workflow turn when the store cancels a checkpoint write ([394d473](https://github.com/oxface/gloaming/commit/394d473b76e3be24d1b20c2584bd2adbd4f58ec3))
* **agents:** refuse a start input that a request port or sub-workflow drops ([#937](https://github.com/oxface/gloaming/issues/937)) ([c9bbef0](https://github.com/oxface/gloaming/commit/c9bbef0e131e57b20b9075bcf821b37af42e2e7b))
* **efcore:** name the scoped context factory when a record belongs to another partition ([9023a29](https://github.com/oxface/gloaming/commit/9023a292068768c8a1f2151c20b1bec5d122bba1))
* **messaging:** count SQL Server inbox dead letters from their index alone ([6af87d1](https://github.com/oxface/gloaming/commit/6af87d1575153f580a5a7acac38c4cd09b65c1e8))
* **messaging:** keep the transaction count of an inbox step by its deliveries ([57acdd9](https://github.com/oxface/gloaming/commit/57acdd983aabb0606e354b507ade525fb6eed941))
* **messaging:** notice an inner transaction a SQL Server handler left open ([0edcfcb](https://github.com/oxface/gloaming/commit/0edcfcb9358bef106147973e9602b547036ab885))
* **messaging:** refuse an inbox worker whose context retries at startup ([#949](https://github.com/oxface/gloaming/issues/949)) ([d4363bf](https://github.com/oxface/gloaming/commit/d4363bfb97fe96ee025b188c54764ae15ed69d1a))
* **messaging:** refuse an oversized workflow request before writing the row ([9a80844](https://github.com/oxface/gloaming/commit/9a80844581266b9a10c453529c76aacb9154f130))
* **messaging:** refuse due intents that name another outbox than their store ([75bc4c8](https://github.com/oxface/gloaming/commit/75bc4c8d679e9cbbe2321421369bfef12d14f914))
* **messaging:** refuse two tables for the outbox or inbox of one store ([#899](https://github.com/oxface/gloaming/issues/899)) ([12550e1](https://github.com/oxface/gloaming/commit/12550e1daf2a2f3114530e7d361ec5a8dba22ef6))
* **messaging:** report a statement the outbox deadline cancelled as a timeout ([f06de54](https://github.com/oxface/gloaming/commit/f06de54ffcdf7853d028ed553e02690ba53fa94d)), refs [#845](https://github.com/oxface/gloaming/issues/845)
* **messaging:** wait at least a millisecond between idle or failed attempts ([4b693ff](https://github.com/oxface/gloaming/commit/4b693ffd1394f12035c5dad7f1bbda009632c257))
* **storage-verification:** keep SQLite names with a dollar sign or other characters whole ([bd4bc3c](https://github.com/oxface/gloaming/commit/bd4bc3cee9690a7cdefe04421296a46b9e831050)), refs [#856](https://github.com/oxface/gloaming/issues/856)
* **storage-verification:** read a byte order mark and an open comment as SQLite does ([e25e4d3](https://github.com/oxface/gloaming/commit/e25e4d39dc1bf113d12494076fb162691fb5d7fa)), refs [#856](https://github.com/oxface/gloaming/issues/856)


### Documentation

* **messaging:** say what a failure policy changes for a late database error ([6d480d6](https://github.com/oxface/gloaming/commit/6d480d620f2762c372109a84772ab665be9de8fc))

## [0.4.0](https://github.com/oxface/gloaming/compare/gloaming-v0.3.0...gloaming-v0.4.0) (2026-12-30)


### ⚠ BREAKING CHANGES

* Add the new time column to the tables of workflows, contribution sets, recurring intents and command receipts before the new version runs. See [command receipts](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#command-receipts) and [Messaging tables](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#messaging-tables).
* **agents:** Add a migration for each context that maps agent history, checkpoints, a conversation transcript or the audit table, shorten a table name that makes a key or index name too long, and rename keys that have a trailing space, a control character or an unpaired surrogate. See [agents and conversations](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#agents-and-conversations) and [auditing](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#auditing).
* Update SQL and grants that name the feed checkpoint column `definition`, read the workflow column `operations` or name the receipts check `ck_command_receipt_format`. See [the committed event feed](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#the-committed-event-feed), [workflows](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#messaging-workflows) and [command receipts](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#command-receipts).
* Give an explicit type where you relied on the inferred type of a `UseRls` result or of a `UseRls` or `ConfigureAudit` method group. See [tenant ownership and row security](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#tenant-ownership-and-row-security) and [auditing](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#auditing).
* Call `AddPostgresRecurringIntents` where you called `AddPostgresRecurrence`: [due intents, contribution sets and recurrence](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#messaging-due-intents-contribution-sets-and-recurrence).
* **event-reactions:** Declare `HasEventReactions()` in the model, save the context that the operation's scope provides, and pass event sources as `IPendingEventSource`: [event reactions](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#event-reactions).
* **agents:** Pass an `IDbContextFactory` to the history, checkpoint and transcript stores, save your own changes yourself, and add a migration for the renamed columns: [agents and conversations](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#agents-and-conversations).
* **messaging:** Pass your transaction to each call, and give a recurrence its calendar and its rule for missed occurrences as two arguments: [due intents, contribution sets and recurrence](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#messaging-due-intents-contribution-sets-and-recurrence).
* **messaging:** Name tables with `StorageTable`, pass your transaction to `EnqueueAsync`, `ReceiveAsync` and `ProcessAsync`, commit it when `ProcessAsync` returns, pass `DispatchAsync` an open connection without a transaction, and check the results of the last two. See [outbox and inbox](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#messaging-outbox-and-inbox).
* **messaging:** Rename the spans, attributes and metric tags in dashboards, alerts and samplers: [telemetry](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#messaging-outbox-and-inbox).
* **messaging:** Combine subscription policies in one policy per store and branch on `InboxFailure.SubscriptionKey`. See [outbox and inbox](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#messaging-outbox-and-inbox).
* **messaging:** Pass your own `ConnectionFactory` to `RabbitMqSession.OpenAsync`. To await terminal shutdown, disable automatic recovery. See [RabbitMQ](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#messaging-rabbitmq).
* **eventsourcing:** Recreate the feed with the new script, declare the columns to capture and restart projections with `ProjectionRunner`. See [the committed event feed](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#the-committed-event-feed).
* **command-receipts:** Pass your `DbTransaction` to the receipt store, retain the result with `RetainAsync`, and keep the table in your migrations: [command receipts](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#command-receipts).
* Move to .NET 11, EF Core 11 and Npgsql 11, and replace each package ID that has another name or content now: [packages](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#packages).
* Check cancellation handling, ended transactions, repeated registrations, change detection and stored JSON. See [what reaches every family](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#what-reaches-every-family).
* Update exception handlers for unreadable data, stream conflicts and unconfirmed outcomes. See [exception types](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#exception-types).
* Use a container that supports keyed services for Messaging stores, command receipts and row security. See [storage verification](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#storage-verification).
* **efcore:** Remove Gloaming validation calls from your save overrides and register each guard that the model needs. See [save guards](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#save-guards).
* **eventsourcing:** Derive a store with inline state from `InlineStateEventStore`, register its rebuilder by itself, drop your save after a rebuild, and add a migration for the renamed checks: [event sourcing](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#event-sourcing).
* **skill:** Copy the patterns from the release tag instead of installing the npm package: [modular monolith patterns](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#modular-monolith-patterns).
* **messaging:** Add a migration for every Messaging table, or take the tables out of the model, and check grants and row security: [Messaging tables](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#messaging-tables).
* **messaging:** Register a workflow with its table and a built definition, whose steps are classes, and finish running workflows on 0.3.0 first: [workflows](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#messaging-workflows).
* **tenancy:** Declare the row security setting once in the model, register row security once for each context, and deploy the policies with `TenantRls.ApplyAsync` instead of migrations: [tenant ownership and row security](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#tenant-ownership-and-row-security).
* **tenancy:** Register HTTP tenancy with a resolver or a preset and check pipeline order and short-circuit endpoints. See [HTTP tenancy](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#http-tenancy).
* **actor-identity:** Take an `IdentifiedActor` from `RequireIdentifiedActor()`, and add the middleware with `UseHttpActorContext()`: [actor identity](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#actor-identity).
* **auditing:** Reorder the arguments of `new AuditEntry(…)`: the outcome is optional and comes after the details: [auditing](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#auditing).
* **evaluations:** Implement `IEvaluationTarget` and `IEvaluationCheck` where you passed delegates: [evaluations](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#evaluations).
* **tenancy:** Call `context.RequireTenant()` and rebuild projects that call it. See [tenant context](https://github.com/oxface/gloaming/blob/gloaming-v0.4.0/docs/upgrading.md#tenant-context).

### Features

* **actor-identity:** register the actor context without HTTP with `AddActorContext` ([#371](https://github.com/oxface/gloaming/issues/371)) ([b2a2f34](https://github.com/oxface/gloaming/commit/b2a2f34d7fd949328be46445dd86c9e679f1e289))
* **actor-identity:** return a non-null identity from `ActorContext.RequireIdentifiedActor` ([#452](https://github.com/oxface/gloaming/issues/452)) ([b2a2f34](https://github.com/oxface/gloaming/commit/b2a2f34d7fd949328be46445dd86c9e679f1e289))
* add a time column to workflows, contribution sets, recurring intents and receipts ([83537a1](https://github.com/oxface/gloaming/commit/83537a1c4759674ebe11bf36c8fa31dcbbd42443))
* add a typed UseRls overload and a default audit table name ([ff21541](https://github.com/oxface/gloaming/commit/ff21541f594373f14acf8976e4329c9645488766))
* **ado-net:** one shared home for the ADO.NET helpers of the storage packages ([#816](https://github.com/oxface/gloaming/issues/816)) ([88dae7b](https://github.com/oxface/gloaming/commit/88dae7b6b7a16ae5739f4ad00dd556c12100b5e8))
* **agents:** bound each agent checkpoint to 8 MiB unless the store sets another limit ([#271](https://github.com/oxface/gloaming/issues/271)) ([dfde120](https://github.com/oxface/gloaming/commit/dfde1200875505f99fb355e988a076e7289cb64e))
* **agents:** let the checkpoint and history stores write without a transaction ([#271](https://github.com/oxface/gloaming/issues/271)) ([dfde120](https://github.com/oxface/gloaming/commit/dfde1200875505f99fb355e988a076e7289cb64e))
* **agents:** report a failed workflow with `WorkflowTurnFailedException` ([#363](https://github.com/oxface/gloaming/issues/363)) ([dfde120](https://github.com/oxface/gloaming/commit/dfde1200875505f99fb355e988a076e7289cb64e))
* **agents:** run a workflow turn without checkpoints with `StartWithoutCheckpointsAsync` ([#171](https://github.com/oxface/gloaming/issues/171)) ([dfde120](https://github.com/oxface/gloaming/commit/dfde1200875505f99fb355e988a076e7289cb64e))
* **agents:** settle the keys, names and time column of the agent tables ([cecb15e](https://github.com/oxface/gloaming/commit/cecb15e02dac004edda7edda0fe2b7a7b348c711))
* **auditing:** make the outcome of an `AuditEntry` optional ([#479](https://github.com/oxface/gloaming/issues/479)) ([b2a2f34](https://github.com/oxface/gloaming/commit/b2a2f34d7fd949328be46445dd86c9e679f1e289))
* **command-receipts:** map the PostgreSQL table for EF migrations ([f1b4f46](https://github.com/oxface/gloaming/commit/f1b4f46d13897b7474c0d50fffd778cafe874311)), refs [#679](https://github.com/oxface/gloaming/issues/679)
* **command-receipts:** map the SQL Server table for EF migrations ([6924213](https://github.com/oxface/gloaming/commit/69242136bbe9dad9479379c9a79b7d230d434f36)), refs [#679](https://github.com/oxface/gloaming/issues/679)
* **command-receipts:** map the SQLite table for EF migrations ([3d2df32](https://github.com/oxface/gloaming/commit/3d2df327b81cdfa30f90a9a0208c637c45be0c60)), refs [#679](https://github.com/oxface/gloaming/issues/679)
* **command-receipts:** name the constraints of the SQL Server table ([bf8680c](https://github.com/oxface/gloaming/commit/bf8680c867969dd7dc694253657fa86802033ed8)), refs [#679](https://github.com/oxface/gloaming/issues/679)
* **command-receipts:** name the format version check of the SQLite table ([249c9a2](https://github.com/oxface/gloaming/commit/249c9a2c5c694ceae751c1ca421d0acc1454dcbe)), refs [#679](https://github.com/oxface/gloaming/issues/679)
* **command-receipts:** read the conflicting key from `CommandReceiptConflictException` ([#659](https://github.com/oxface/gloaming/issues/659)) ([b694d4f](https://github.com/oxface/gloaming/commit/b694d4f455fdd9b0b8d0873b86c3f1c5e14bdaab))
* **command-receipts:** run receipts on the caller's transaction on three databases ([#314](https://github.com/oxface/gloaming/issues/314)) ([b694d4f](https://github.com/oxface/gloaming/commit/b694d4f455fdd9b0b8d0873b86c3f1c5e14bdaab))
* **command-receipts:** set the input and result limit with `maxTextBytes`, 1 MiB by default ([#513](https://github.com/oxface/gloaming/issues/513)) ([b694d4f](https://github.com/oxface/gloaming/commit/b694d4f455fdd9b0b8d0873b86c3f1c5e14bdaab))
* **command-receipts:** verify and register receipt tables ([c80c14b](https://github.com/oxface/gloaming/commit/c80c14bc44ddc408ef2a60fded351c313e6108f2))
* **conversations:** let a transcript set how much text it keeps ([#513](https://github.com/oxface/gloaming/issues/513)) ([dfde120](https://github.com/oxface/gloaming/commit/dfde1200875505f99fb355e988a076e7289cb64e))
* **efcore:** add CallerTransaction members that put a context on the caller's connection ([ff65cc0](https://github.com/oxface/gloaming/commit/ff65cc074692ae74b3fe0bad10a8bf43b9b92a9d))
* **efcore:** add CallerTransaction.RequireOpenOrNone for work that needs no transaction ([b26f525](https://github.com/oxface/gloaming/commit/b26f5256272bbf16850d6288d6c6004210a2d173))
* **efcore:** move UseSqliteStrictTables to a package of its own ([1a3866e](https://github.com/oxface/gloaming/commit/1a3866e2c85c7b2809ace5fc696546f5d698fcbb)), refs [#679](https://github.com/oxface/gloaming/issues/679)
* **efcore:** name the missing registration when a save capability is required ([#302](https://github.com/oxface/gloaming/issues/302)) ([a04a325](https://github.com/oxface/gloaming/commit/a04a325dfb136218e4c835295acb26a2a2d93498))
* **efcore:** share one append-only partition rule for agent and conversation stores ([a04a325](https://github.com/oxface/gloaming/commit/a04a325dfb136218e4c835295acb26a2a2d93498))
* **evaluations:** let an observer inspect the exception that stopped an attempt ([#271](https://github.com/oxface/gloaming/issues/271)) ([b2a2f34](https://github.com/oxface/gloaming/commit/b2a2f34d7fd949328be46445dd86c9e679f1e289))
* **eventsourcing:** add EventFeedSource.MaxKeyBytes for the key bound of every feed ([0231461](https://github.com/oxface/gloaming/commit/0231461bba3bdf4cf34531f7eec5cec9cd3d3613))
* **eventsourcing:** add EventFeedSource.RequiresValue for the columns that hold no null ([f21005f](https://github.com/oxface/gloaming/commit/f21005ff2e91346cac1634ce738c0ba8875b7bcd))
* **eventsourcing:** classify a lost stream race without constraint names ([#269](https://github.com/oxface/gloaming/issues/269)) ([b8b4e70](https://github.com/oxface/gloaming/commit/b8b4e70c039fcc957e434525151e9c4a15f28cbb))
* **eventsourcing:** name the stream or projection in version and commit failures ([#659](https://github.com/oxface/gloaming/issues/659)) ([b8b4e70](https://github.com/oxface/gloaming/commit/b8b4e70c039fcc957e434525151e9c4a15f28cbb))
* **eventsourcing:** read a committed event feed on SQLite ([#369](https://github.com/oxface/gloaming/issues/369)) ([1b8798d](https://github.com/oxface/gloaming/commit/1b8798df0e4f93fa50a7d1c0a643a527deb3b0fb))
* **eventsourcing:** report an unexpected stream version with `StreamVersionMismatchException` ([#357](https://github.com/oxface/gloaming/issues/357)) ([b8b4e70](https://github.com/oxface/gloaming/commit/b8b4e70c039fcc957e434525151e9c4a15f28cbb))
* **eventsourcing:** supply an `IUniqueViolationClassifier` for lost inserts and regeneration retries ([#357](https://github.com/oxface/gloaming/issues/357)) ([b8b4e70](https://github.com/oxface/gloaming/commit/b8b4e70c039fcc957e434525151e9c4a15f28cbb))
* **json:** bound number expansion while admitting every finite `double` written by System.Text.Json ([#513](https://github.com/oxface/gloaming/issues/513)) ([6f7e8df](https://github.com/oxface/gloaming/commit/6f7e8dfb4b1517ca709a43b2ed7f6330bb4d9384))
* **json:** check text for storage with `TextAdmission` ([#283](https://github.com/oxface/gloaming/issues/283)) ([6f7e8df](https://github.com/oxface/gloaming/commit/6f7e8dfb4b1517ca709a43b2ed7f6330bb4d9384))
* **json:** expose canonical JSON admission in its own package ([17c00e5](https://github.com/oxface/gloaming/commit/17c00e58a2619b34172242d70c2ea67131ba5336))
* **json:** remove whitespace between JSON tokens with `JsonText.Compact` ([#340](https://github.com/oxface/gloaming/issues/340)) ([6f7e8df](https://github.com/oxface/gloaming/commit/6f7e8dfb4b1517ca709a43b2ed7f6330bb4d9384))
* **messaging:** add Gloaming.Messaging.Kafka with the envelope mapping ([54fea44](https://github.com/oxface/gloaming/commit/54fea444ea6761bbdfbd82d0b1ace993d17f6a2a))
* **messaging:** add IncomingEnvelope.DecodeText for the header values of a delivery ([dbf4789](https://github.com/oxface/gloaming/commit/dbf4789708c6b69d282be6e6269a62f857972f6e))
* **messaging:** add IncomingEnvelope.Read for the envelope mappings of transports ([feacf33](https://github.com/oxface/gloaming/commit/feacf33f2caed7681efcefab8a563749d0e9b482))
* **messaging:** add OutgoingEnvelope for the trace context that a transport writes ([329782a](https://github.com/oxface/gloaming/commit/329782a6a4d537ba16e8e3ca4ae44f551fe3f1c8))
* **messaging:** add SQL Server outbox and inbox storage ([#324](https://github.com/oxface/gloaming/issues/324)) ([c3a9fd0](https://github.com/oxface/gloaming/commit/c3a9fd005f155583d9055f3fa35c5e7cb5422d5b))
* **messaging:** add SQLite outbox and inbox storage ([#323](https://github.com/oxface/gloaming/issues/323)) ([e660e02](https://github.com/oxface/gloaming/commit/e660e020aefbc403c5c957493cb909db48f8ef7a))
* **messaging:** admit a zero inbox retry delay, as the outbox does ([#277](https://github.com/oxface/gloaming/issues/277)) ([bf81614](https://github.com/oxface/gloaming/commit/bf816145ab7c67ad6ee38b83ba235d01f035a577))
* **messaging:** create workflow tables with the storage packages' SQL scripts ([#521](https://github.com/oxface/gloaming/issues/521)) ([9385e41](https://github.com/oxface/gloaming/commit/9385e41570c1f5f4672a38b968bf320254bd94d5))
* **messaging:** delete released and suppressed due intents in bounded batches ([#493](https://github.com/oxface/gloaming/issues/493)) ([371472c](https://github.com/oxface/gloaming/commit/371472c14050de244bf4b810457f3892f635054d))
* **messaging:** dispatch in batches from the hosted outbox worker ([#809](https://github.com/oxface/gloaming/issues/809)) ([383111f](https://github.com/oxface/gloaming/commit/383111faf74447e358ea93e5d4aea99ae4983d8e))
* **messaging:** dispatch several outbox messages in one batch ([de75458](https://github.com/oxface/gloaming/commit/de75458a8fe52c05f81137ea1349ebfc486de53d))
* **messaging:** expose the RabbitMQ session's connection ([12004ab](https://github.com/oxface/gloaming/commit/12004ab89adeb482bce8c90bc0957ba626f36830))
* **messaging:** inbox worker with a batch size ([627e51c](https://github.com/oxface/gloaming/commit/627e51c4e609a1026f9c818bd9d433ccfed89c26)), refs [#434](https://github.com/oxface/gloaming/issues/434)
* **messaging:** map message envelopes to AMQP properties in the RabbitMQ package ([71fbb13](https://github.com/oxface/gloaming/commit/71fbb131b2bce1261e6d43d23fc4d8d01a9a168a))
* **messaging:** map the PostgreSQL tables for EF migrations ([76229d6](https://github.com/oxface/gloaming/commit/76229d63d95045c4a629977bba5500ba41c17a1a))
* **messaging:** map the retention indexes and bound candidate selection by the statement clock ([#291](https://github.com/oxface/gloaming/issues/291)) ([a4e8c13](https://github.com/oxface/gloaming/commit/a4e8c139bf610324c1f3834a1b001c7d8a79f390))
* **messaging:** map the SQL Server tables for EF migrations ([50c726c](https://github.com/oxface/gloaming/commit/50c726c4a7253f374f26439db4ea6ba62afed779))
* **messaging:** map the SQLite tables for EF migrations ([c317927](https://github.com/oxface/gloaming/commit/c31792783f9609fe5a7600e1b4edec124d3df60d))
* **messaging:** name the constraints of the SQL Server tables ([9df2bb9](https://github.com/oxface/gloaming/commit/9df2bb9d311bb515836a1ba14acbeefde0f4ae08))
* **messaging:** open RabbitMQ sessions from a native factory and await terminal shutdown ([#363](https://github.com/oxface/gloaming/issues/363)) ([326e145](https://github.com/oxface/gloaming/commit/326e1452ea70a09d0b4d2dc82ba89660bc3048ea))
* **messaging:** process several inbox deliveries in one transaction ([#829](https://github.com/oxface/gloaming/issues/829)) ([1d55743](https://github.com/oxface/gloaming/commit/1d55743fa6a696b65b36ec4ae87495ab924a77b1))
* **messaging:** read the set key and contributor ID from `ContributionConflictException` ([#659](https://github.com/oxface/gloaming/issues/659)) ([c900a2e](https://github.com/oxface/gloaming/commit/c900a2e00b618e9823e976a3a37749a89849dae5))
* **messaging:** register inbox handlers and failure policies from `Gloaming.Messaging` ([#371](https://github.com/oxface/gloaming/issues/371)) ([b20655d](https://github.com/oxface/gloaming/commit/b20655da9a3d74f3b167c1cd5b5c799ec2d66efa))
* **messaging:** register the EF connection and transaction sources ([eec5a49](https://github.com/oxface/gloaming/commit/eec5a494de3d849c63f0274e613e83b92d82f0f1))
* **messaging:** rename dispatch and processing spans, the correlation attribute and metric tags ([#560](https://github.com/oxface/gloaming/issues/560)) ([b20655d](https://github.com/oxface/gloaming/commit/b20655da9a3d74f3b167c1cd5b5c799ec2d66efa))
* **messaging:** resolve recurring intents through `IRecurringIntents` ([#755](https://github.com/oxface/gloaming/issues/755)) ([c900a2e](https://github.com/oxface/gloaming/commit/c900a2e00b618e9823e976a3a37749a89849dae5))
* **messaging:** run workflows on SQL Server and SQLite ([#521](https://github.com/oxface/gloaming/issues/521)) ([9385e41](https://github.com/oxface/gloaming/commit/9385e41570c1f5f4672a38b968bf320254bd94d5))
* **messaging:** share dead-letter page admission between storage packages ([c3a9fd0](https://github.com/oxface/gloaming/commit/c3a9fd005f155583d9055f3fa35c5e7cb5422d5b))
* **messaging:** share store option rules across storage packages ([c3a9fd0](https://github.com/oxface/gloaming/commit/c3a9fd005f155583d9055f3fa35c5e7cb5422d5b))
* **messaging:** store due intents and contribution sets on SQLite ([16c9066](https://github.com/oxface/gloaming/commit/16c906601216fadb65d5b725c32a571b0e630f6c))
* **messaging:** store recurrences on SQLite ([#530](https://github.com/oxface/gloaming/issues/530)) ([c900a2e](https://github.com/oxface/gloaming/commit/c900a2e00b618e9823e976a3a37749a89849dae5))
* **messaging:** verify all registered storage with one call ([cb3d254](https://github.com/oxface/gloaming/commit/cb3d254169b4993c75dc3d83d0b6f6e2062bf9ef))
* **messaging:** verify live tables against the DDL text ([77c1257](https://github.com/oxface/gloaming/commit/77c1257537b6423f530af78e841d7127bbaa4267))
* **messaging:** wait on PostgreSQL for a workflow start that has not committed ([9f5701a](https://github.com/oxface/gloaming/commit/9f5701abea316002e608cc53fe6445671c544294))
* **messaging:** write due intents and contribution sets with SQL on the caller's transaction ([#373](https://github.com/oxface/gloaming/issues/373)) ([c900a2e](https://github.com/oxface/gloaming/commit/c900a2e00b618e9823e976a3a37749a89849dae5))
* name agent and conversation columns in snake_case ([#609](https://github.com/oxface/gloaming/issues/609)) ([cdde613](https://github.com/oxface/gloaming/commit/cdde613d8306906be63d4eb37d8fcbe33f05fa5c))
* **persistence:** accept No Reset On Close for transaction-local row security ([48263b1](https://github.com/oxface/gloaming/commit/48263b1e99e2824e77eb920c752cce12f3d7c652))
* **persistence:** configure tenant ownership from a context parameter ([80a57c7](https://github.com/oxface/gloaming/commit/80a57c791f4b96257881e1ca0dd8670aa7bd3abc))
* **persistence:** give the tenant ownership filter a default name ([11eaadf](https://github.com/oxface/gloaming/commit/11eaadf111f8333740f3ebc0078db7d03b10b8a6))
* **persistence:** public tenant-ownership metadata for providers ([#235](https://github.com/oxface/gloaming/issues/235)) ([de594c3](https://github.com/oxface/gloaming/commit/de594c3f18bbbffb891486c76f722b7ebf9fdf66))
* **persistence:** return the row security policy script that ApplyAsync executes ([0aa0327](https://github.com/oxface/gloaming/commit/0aa032756d4173e6dd37e6ac6b30e155ab1dc972))
* **persistence:** verify row security with the one storage call ([7eea6b4](https://github.com/oxface/gloaming/commit/7eea6b42c245d2989b52a6e5dda07815f90cacff))
* **tenancy:** accept a `Guid` tenant on a `uuid` column under row security ([#153](https://github.com/oxface/gloaming/issues/153)) ([798a922](https://github.com/oxface/gloaming/commit/798a922c79e825aa3633a2942d6c8c01d9d56a7d))
* **tenancy:** admit an exempt role to a table under row security, for work that crosses tenants ([#188](https://github.com/oxface/gloaming/issues/188)) ([48f2a50](https://github.com/oxface/gloaming/commit/48f2a50f56cdd128e2038a7735e2be6bc8a443aa))
* **tenancy:** deploy the row security policies from the model with `TenantRls.ApplyAsync` ([#273](https://github.com/oxface/gloaming/issues/273)) ([798a922](https://github.com/oxface/gloaming/commit/798a922c79e825aa3633a2942d6c8c01d9d56a7d))
* **tenancy:** let a context of another scope join its tenant's transaction ([e9dfe51](https://github.com/oxface/gloaming/commit/e9dfe5192846fa3f72b84a10d5e5b9e4492f3f61)), refs [#434](https://github.com/oxface/gloaming/issues/434)
* **tenancy:** let a second context join the transaction of the same tenant under row security ([#186](https://github.com/oxface/gloaming/issues/186)) ([54296f6](https://github.com/oxface/gloaming/commit/54296f628200226e05bc66a9bf336afb22deaac5))
* **tenancy:** read under row security without a transaction with `RlsScope.TransactionOrConnection` ([#159](https://github.com/oxface/gloaming/issues/159)) ([798a922](https://github.com/oxface/gloaming/commit/798a922c79e825aa3633a2942d6c8c01d9d56a7d))
* **tenancy:** register the tenant context without HTTP with `AddTenantContext` ([#371](https://github.com/oxface/gloaming/issues/371)) ([b2a2f34](https://github.com/oxface/gloaming/commit/b2a2f34d7fd949328be46445dd86c9e679f1e289))
* **tenancy:** reject a switched database role when verifying row security ([#519](https://github.com/oxface/gloaming/issues/519)) ([798a922](https://github.com/oxface/gloaming/commit/798a922c79e825aa3633a2942d6c8c01d9d56a7d))
* **tenancy:** verify the deployed policies and the runtime login with `TenantRls.VerifyAsync` ([#160](https://github.com/oxface/gloaming/issues/160)) ([67d0a97](https://github.com/oxface/gloaming/commit/67d0a974255d27d6f7cded8933955c4c14be31ce))


### Bug Fixes

* **actoridentity:** keep the first actor when error handling re-executes in a fresh scope ([d50fc6c](https://github.com/oxface/gloaming/commit/d50fc6c222bf9065acb86e94b3b803a02f0754c8))
* **agents:** bound each EF chat-history snapshot in bytes ([#213](https://github.com/oxface/gloaming/issues/213)) ([baec4b7](https://github.com/oxface/gloaming/commit/baec4b790526c3ba410f467c0f8ae350ab3f3bf8))
* **agents:** drop redundant Microsoft.Agents.AI package references ([08ffeb7](https://github.com/oxface/gloaming/commit/08ffeb7757e2e530dee5e701fbf488d46b11b793))
* **agents:** honor shutdown during a workflow turn without checkpoints ([#171](https://github.com/oxface/gloaming/issues/171)) ([dfde120](https://github.com/oxface/gloaming/commit/dfde1200875505f99fb355e988a076e7289cb64e))
* **agents:** preserve a failed workflow turn when cleanup also fails ([#271](https://github.com/oxface/gloaming/issues/271)) ([dfde120](https://github.com/oxface/gloaming/commit/dfde1200875505f99fb355e988a076e7289cb64e))
* **agents:** refuse a workflow input of a type the workflow does not accept ([#713](https://github.com/oxface/gloaming/issues/713)) ([e71a836](https://github.com/oxface/gloaming/commit/e71a836d9ff1057817b14c4997241947815d2ec9))
* **agents:** refuse invalid UTF-8 with `JsonException` in the transcript and checkpoint stores ([#715](https://github.com/oxface/gloaming/issues/715)) ([4880ae2](https://github.com/oxface/gloaming/commit/4880ae2faff9132aa875a54313d9c5f8318118c5))
* **agents:** report cancellation during disposal of a completed workflow turn ([#271](https://github.com/oxface/gloaming/issues/271)) ([dfde120](https://github.com/oxface/gloaming/commit/dfde1200875505f99fb355e988a076e7289cb64e))
* **agents:** save only the store's own row in a history or checkpoint write ([#510](https://github.com/oxface/gloaming/issues/510)) ([dfde120](https://github.com/oxface/gloaming/commit/dfde1200875505f99fb355e988a076e7289cb64e))
* align four stored and transmitted names ([8d4f496](https://github.com/oxface/gloaming/commit/8d4f4965f4b7e8abdee83f930ca93f694daad7c6))
* align PostgreSQL identifier diagnostics by grammar ([722d2c2](https://github.com/oxface/gloaming/commit/722d2c2fd35df848ded082851cc955952b390f68))
* **auditing:** check tracked edits, deletions and the staging transaction without comparing the staged fields ([#479](https://github.com/oxface/gloaming/issues/479)) ([b2a2f34](https://github.com/oxface/gloaming/commit/b2a2f34d7fd949328be46445dd86c9e679f1e289))
* **command-receipts:** declare no database driver that the package does not use ([#453](https://github.com/oxface/gloaming/issues/453)) ([ec3a8a6](https://github.com/oxface/gloaming/commit/ec3a8a671ef551c34f439e33b3d96093c9b7fcaa))
* **command-receipts:** name SQL Server constraints by the rule that Messaging has ([2facd9f](https://github.com/oxface/gloaming/commit/2facd9f29a2dc555ee21d1f97b1c1c6e6f0ecb4e))
* **command-receipts:** name the rejected key parameter ([33afca4](https://github.com/oxface/gloaming/commit/33afca4bbab5bb01bda5e9398d5f5fb7e720d06f))
* **command-receipts:** omit the payload from the text of a receipt result ([#560](https://github.com/oxface/gloaming/issues/560)) ([b694d4f](https://github.com/oxface/gloaming/commit/b694d4f455fdd9b0b8d0873b86c3f1c5e14bdaab))
* **command-receipts:** refuse a temporary table name in the SQL Server mapping ([04e5c5d](https://github.com/oxface/gloaming/commit/04e5c5db12723e94b30dd890f045776f8cc6a809))
* **command-receipts:** refuse an ambient transaction ([d7a2f36](https://github.com/oxface/gloaming/commit/d7a2f36d2943ac0ae25b271a41c14dab7e052630))
* **command-receipts:** refuse an operation ID in another form in the SQLite table ([985a72b](https://github.com/oxface/gloaming/commit/985a72b1d0dfa5913bb235f4918a586306dc758e))
* **command-receipts:** report an unreadable stored receipt as invalid data ([ff2f4dd](https://github.com/oxface/gloaming/commit/ff2f4dd2376c07e88918494d8d82662a76fd93f5))
* **command-receipts:** throw the caller's cancellation from every receipt operation ([c312b49](https://github.com/oxface/gloaming/commit/c312b493e96dcae734ce8aae85ade34c95d5bcd2))
* **conversations:** save only the entry in a transcript append ([#510](https://github.com/oxface/gloaming/issues/510)) ([dfde120](https://github.com/oxface/gloaming/commit/dfde1200875505f99fb355e988a076e7289cb64e))
* **conversations:** store transcript occurrence times in UTC ([#271](https://github.com/oxface/gloaming/issues/271)) ([dfde120](https://github.com/oxface/gloaming/commit/dfde1200875505f99fb355e988a076e7289cb64e))
* **deps:** take RabbitMQ.Client 7.3.1 ([fe3122a](https://github.com/oxface/gloaming/commit/fe3122a9a75b55cd2513c56c2292b31e1b0b863c))
* **efcore:** keep each context's operation apart in a shared save coordinator ([a04a325](https://github.com/oxface/gloaming/commit/a04a325dfb136218e4c835295acb26a2a2d93498))
* **efcore:** leave change detection to the consumer when automatic detection is off ([#338](https://github.com/oxface/gloaming/issues/338)) ([08bb6da](https://github.com/oxface/gloaming/commit/08bb6da23b088362d418439079c53986199100ab))
* **efcore:** share one check for the open transaction ([c7fdc12](https://github.com/oxface/gloaming/commit/c7fdc12f3e9eb54c1c8f577c3519ad63c45c152b))
* **evaluations:** accept any positive `MaxConcurrency` ([#752](https://github.com/oxface/gloaming/issues/752)) ([b2a2f34](https://github.com/oxface/gloaming/commit/b2a2f34d7fd949328be46445dd86c9e679f1e289))
* **evaluations:** name only the exception type in the text of an evaluation failure ([344bbb8](https://github.com/oxface/gloaming/commit/344bbb83c04d577a99cb7277bb79f4379c4a0276)), refs [#434](https://github.com/oxface/gloaming/issues/434)
* **evaluations:** name what an evaluation run refuses ([05a57ab](https://github.com/oxface/gloaming/commit/05a57abccde92fc10a397144951f896a98d4cbdc))
* **event-reactions:** name the service in repeated registrations ([0ee2350](https://github.com/oxface/gloaming/commit/0ee23508538a965607ba66485a8411d6f3489152))
* **event-reactions:** refuse a save whose reactions run on another context instance ([#539](https://github.com/oxface/gloaming/issues/539)) ([34b281e](https://github.com/oxface/gloaming/commit/34b281e2ae1316342306f1f964f5997662fe80f9))
* **events:** classify accessor failures in an upcaster as an invalid payload ([#269](https://github.com/oxface/gloaming/issues/269)) ([b8b4e70](https://github.com/oxface/gloaming/commit/b8b4e70c039fcc957e434525151e9c4a15f28cbb))
* **events:** omit payloads from the text of serialized events ([#560](https://github.com/oxface/gloaming/issues/560)) ([b8b4e70](https://github.com/oxface/gloaming/commit/b8b4e70c039fcc957e434525151e9c4a15f28cbb))
* **eventsourcing:** bound event payloads at append ([#157](https://github.com/oxface/gloaming/issues/157)) ([82c592e](https://github.com/oxface/gloaming/commit/82c592e26c36cc21dcacc6521cf57cc357f4138a))
* **eventsourcing:** count feed page bytes in UTF-8 on every server encoding ([1a408fd](https://github.com/oxface/gloaming/commit/1a408fd99e27607d33325d9b877f2fba0ff31d15))
* **eventsourcing:** finish a turn or regeneration whose commit has begun ([#480](https://github.com/oxface/gloaming/issues/480)) ([1b8798d](https://github.com/oxface/gloaming/commit/1b8798df0e4f93fa50a7d1c0a643a527deb3b0fb))
* **eventsourcing:** leave the checkpoint row untouched on idle projection turns ([#272](https://github.com/oxface/gloaming/issues/272)) ([1b8798d](https://github.com/oxface/gloaming/commit/1b8798df0e4f93fa50a7d1c0a643a527deb3b0fb))
* **eventsourcing:** let a feed page be as large as the reader allows ([#480](https://github.com/oxface/gloaming/issues/480)) ([1b8798d](https://github.com/oxface/gloaming/commit/1b8798df0e4f93fa50a7d1c0a643a527deb3b0fb))
* **eventsourcing:** name only the failure type in the text of operation results ([d25e751](https://github.com/oxface/gloaming/commit/d25e751353e7f2f218804dcb09b825997199f0c9)), refs [#434](https://github.com/oxface/gloaming/issues/434)
* **eventsourcing:** omit event data from the text of feed and replay records ([#560](https://github.com/oxface/gloaming/issues/560)) ([b8b4e70](https://github.com/oxface/gloaming/commit/b8b4e70c039fcc957e434525151e9c4a15f28cbb))
* **eventsourcing:** record the time of the stream when the clock is behind it, instead of failing the append ([#269](https://github.com/oxface/gloaming/issues/269)) ([b8b4e70](https://github.com/oxface/gloaming/commit/b8b4e70c039fcc957e434525151e9c4a15f28cbb))
* **eventsourcing:** refuse a feed reducer that replaces the transaction ([0316c73](https://github.com/oxface/gloaming/commit/0316c73cf23d5e5c2048ffb323397451518e3a62))
* **eventsourcing:** refuse a second, different storage configuration ([#557](https://github.com/oxface/gloaming/issues/557)) ([e6b89d3](https://github.com/oxface/gloaming/commit/e6b89d3ee42f035811738155c8956377a91b0912))
* **eventsourcing:** report an unreadable SQLite feed identity as InvalidDataException ([a98e4bc](https://github.com/oxface/gloaming/commit/a98e4bc08f7bf1c90fd9903addd0018280ac466b))
* **eventsourcing:** report faults of a consumer's mapping and reader with their own types ([#709](https://github.com/oxface/gloaming/issues/709)) ([0d096ee](https://github.com/oxface/gloaming/commit/0d096eebb52d9ad9fc9bf8146e7665cfe04faae2))
* **eventsourcing:** store state that was changed in the loaded objects ([#740](https://github.com/oxface/gloaming/issues/740)) ([b8b4e70](https://github.com/oxface/gloaming/commit/b8b4e70c039fcc957e434525151e9c4a15f28cbb))
* **eventsourcing:** support SQL Server with `READ_COMMITTED_SNAPSHOT` off ([#357](https://github.com/oxface/gloaming/issues/357)) ([b8b4e70](https://github.com/oxface/gloaming/commit/b8b4e70c039fcc957e434525151e9c4a15f28cbb))
* **eventsourcing:** throw the caller's cancellation from owned transactions ([ca101a2](https://github.com/oxface/gloaming/commit/ca101a249513fa5bbb9392662729ef5b6918843a))
* **json:** admit every payload through one `JsonAdmission` rule ([#217](https://github.com/oxface/gloaming/issues/217)) ([6f7e8df](https://github.com/oxface/gloaming/commit/6f7e8dfb4b1517ca709a43b2ed7f6330bb4d9384))
* **json:** measure the size budget of JSON in UTF-8 bytes and let each store set it ([#340](https://github.com/oxface/gloaming/issues/340)) ([6f7e8df](https://github.com/oxface/gloaming/commit/6f7e8dfb4b1517ca709a43b2ed7f6330bb4d9384))
* **messaging:** admit only PostgreSQL-storable messages at intake ([#197](https://github.com/oxface/gloaming/issues/197)) ([e894dd0](https://github.com/oxface/gloaming/commit/e894dd05306d1418af54dbee184832d473bc4515))
* **messaging:** apply one key, payload and identity rule on every database ([#368](https://github.com/oxface/gloaming/issues/368)) ([b20655d](https://github.com/oxface/gloaming/commit/b20655da9a3d74f3b167c1cd5b5c799ec2d66efa))
* **messaging:** cancel a publication before its lease ends ([#267](https://github.com/oxface/gloaming/issues/267)) ([b20655d](https://github.com/oxface/gloaming/commit/b20655da9a3d74f3b167c1cd5b5c799ec2d66efa))
* **messaging:** claim from a SQL Server outbox table that has an UPDATE trigger ([fb17db7](https://github.com/oxface/gloaming/commit/fb17db73852711e0f16ef8c2a20717e37d585708)), refs [#434](https://github.com/oxface/gloaming/issues/434)
* **messaging:** close a contribution set whose timeout signal row is gone ([381ad0d](https://github.com/oxface/gloaming/commit/381ad0dc56aa76669fe0917b67dea05f50c3ea5a))
* **messaging:** declare no database driver that a package does not use ([#453](https://github.com/oxface/gloaming/issues/453)) ([ec3a8a6](https://github.com/oxface/gloaming/commit/ec3a8a671ef551c34f439e33b3d96093c9b7fcaa))
* **messaging:** end and count an attempt whose telemetry listener throws at its start ([2dd96d0](https://github.com/oxface/gloaming/commit/2dd96d07b75cd6c125c2cc5e18ef432ef28c9568)), refs [#434](https://github.com/oxface/gloaming/issues/434)
* **messaging:** fail an inbox step on SQL Server whose handler ended its transaction ([1890e38](https://github.com/oxface/gloaming/commit/1890e38d0df6fd6ccf3d9c8c55f13c6bc16a18d3))
* **messaging:** fail an inbox step whose handler replaced its transaction ([0f27e8a](https://github.com/oxface/gloaming/commit/0f27e8a75955bd5db5d0eb7aae3096924014072a))
* **messaging:** fence outbox completion and accounting on the lease token only ([#339](https://github.com/oxface/gloaming/issues/339)) ([50ccd19](https://github.com/oxface/gloaming/commit/50ccd19e635496b884316b5ed82c671811028d2e))
* **messaging:** give one PostgreSQL statement one time ([af6f0bd](https://github.com/oxface/gloaming/commit/af6f0bd04849ec14a915b991387e49f39fc8f9d8))
* **messaging:** keep a ] as ) in SQL Server constraint names ([120169e](https://github.com/oxface/gloaming/commit/120169e253637bf334d093c94ebf68efc87856f4))
* **messaging:** keep a hosted worker running when the host's logger throws ([e1bf79e](https://github.com/oxface/gloaming/commit/e1bf79e908fad080e3a1552b290ea980ec87683c)), refs [#434](https://github.com/oxface/gloaming/issues/434)
* **messaging:** keep a worker polling after an unconfirmed fault ([#370](https://github.com/oxface/gloaming/issues/370)) ([b20655d](https://github.com/oxface/gloaming/commit/b20655da9a3d74f3b167c1cd5b5c799ec2d66efa))
* **messaging:** keep a worker polling when its scope fails to resolve or dispose ([#525](https://github.com/oxface/gloaming/issues/525)) ([b20655d](https://github.com/oxface/gloaming/commit/b20655da9a3d74f3b167c1cd5b5c799ec2d66efa))
* **messaging:** keep outbox retention from deadlocking with a dispatcher ([#814](https://github.com/oxface/gloaming/issues/814)) ([1588580](https://github.com/oxface/gloaming/commit/1588580e88f14f5e69a38ecf68312b0afe65d7ab))
* **messaging:** keep payloads out of the text of retained records ([#560](https://github.com/oxface/gloaming/issues/560)) ([b20655d](https://github.com/oxface/gloaming/commit/b20655da9a3d74f3b167c1cd5b5c799ec2d66efa))
* **messaging:** keep PostgreSQL due-intent retention calls from deadlocking with each other ([8263628](https://github.com/oxface/gloaming/commit/82636289f23e22f99646c422eb21f5ab2d3e8bad)), refs [#434](https://github.com/oxface/gloaming/issues/434)
* **messaging:** keep PostgreSQL inbox retention calls from deadlocking with each other ([#817](https://github.com/oxface/gloaming/issues/817)) ([b20655d](https://github.com/oxface/gloaming/commit/b20655da9a3d74f3b167c1cd5b5c799ec2d66efa))
* **messaging:** keep SQL Server inbox retention out of deadlocks ([#798](https://github.com/oxface/gloaming/issues/798)) ([f42c001](https://github.com/oxface/gloaming/commit/f42c0011e96c350d2ebefee05bc4e09de02c0cb0)), refs [#434](https://github.com/oxface/gloaming/issues/434)
* **messaging:** keep SQL Server retention from deadlocking with an enqueue or intake ([bf1fb93](https://github.com/oxface/gloaming/commit/bf1fb930999bd9ef63c2b8253cbcc7f5cec9a3cf)), refs [#434](https://github.com/oxface/gloaming/issues/434)
* **messaging:** keep stored values out of worker logs and log each failure once ([#636](https://github.com/oxface/gloaming/issues/636)) ([ec3e970](https://github.com/oxface/gloaming/commit/ec3e970c249716b38bc2c429822bcb567b5962dd))
* **messaging:** keep the route selection fixed when the caller changes the original list ([#527](https://github.com/oxface/gloaming/issues/527)) ([b20655d](https://github.com/oxface/gloaming/commit/b20655da9a3d74f3b167c1cd5b5c799ec2d66efa))
* **messaging:** leave the .NET runtime version out of recurrence matching ([#278](https://github.com/oxface/gloaming/issues/278)) ([c900a2e](https://github.com/oxface/gloaming/commit/c900a2e00b618e9823e976a3a37749a89849dae5))
* **messaging:** log both groups of an unconfirmed batch when the logger throws at one ([bf35727](https://github.com/oxface/gloaming/commit/bf357275ff01dd8c405a83121fefae20a2b7cdd1)), refs [#434](https://github.com/oxface/gloaming/issues/434)
* **messaging:** log why a stored row cannot be read and whether it was dead-lettered ([7c4304d](https://github.com/oxface/gloaming/commit/7c4304d29e103010e1ec20ad77a82fada62368d9))
* **messaging:** plan an earlier recurrence observation at the retained one ([#337](https://github.com/oxface/gloaming/issues/337)) ([c900a2e](https://github.com/oxface/gloaming/commit/c900a2e00b618e9823e976a3a37749a89849dae5))
* **messaging:** read the SQL Server clock once in each command ([448e96b](https://github.com/oxface/gloaming/commit/448e96b0c7de757761464f3fa1e6f9aabf635298))
* **messaging:** record a known outcome also after a cancellation ([#267](https://github.com/oxface/gloaming/issues/267)) ([b20655d](https://github.com/oxface/gloaming/commit/b20655da9a3d74f3b167c1cd5b5c799ec2d66efa))
* **messaging:** record one message's outcome beside a logger or listener that throws ([0e8e653](https://github.com/oxface/gloaming/commit/0e8e65308ccd667a70c73f4cddc845728a7f5c64)), refs [#434](https://github.com/oxface/gloaming/issues/434)
* **messaging:** recover unreadable retained envelopes ([#198](https://github.com/oxface/gloaming/issues/198)) ([ba815ce](https://github.com/oxface/gloaming/commit/ba815ce38ed179df28696301efbd7f0813da517c))
* **messaging:** refuse a key with a character below U+0020 ([#828](https://github.com/oxface/gloaming/issues/828)) ([e3827cb](https://github.com/oxface/gloaming/commit/e3827cbdb98fdc7e6e0504f37329a62aff13cddb))
* **messaging:** refuse a PostgreSQL workflow turn whose method replaced the transaction ([8026ba3](https://github.com/oxface/gloaming/commit/8026ba381f6ec3570c914057eed0cc4e0717e93b)), refs [#581](https://github.com/oxface/gloaming/issues/581)
* **messaging:** refuse a recurrence calendar answer that does not advance ([e5333bb](https://github.com/oxface/gloaming/commit/e5333bb5efd9c74c199bc1f20f7948b0174b6a20))
* **messaging:** refuse a temporary table name in the SQL Server mappings ([eacad0c](https://github.com/oxface/gloaming/commit/eacad0c91b4cd22ef15cd0db0ae17af723b42d61))
* **messaging:** refuse an identifier in another form in the SQLite tables ([20676f2](https://github.com/oxface/gloaming/commit/20676f259d2cbd85bd11458a17ab10ecd09c1009)), refs [#651](https://github.com/oxface/gloaming/issues/651)
* **messaging:** refuse an outbox lease above 30 days, so that every publication has a deadline ([#808](https://github.com/oxface/gloaming/issues/808)) ([42c214a](https://github.com/oxface/gloaming/commit/42c214a602f5b8890de175e33e7c61e24f42351c))
* **messaging:** refuse recurrence text that is not JSON on PostgreSQL, whose table now needs version 16 or later ([#775](https://github.com/oxface/gloaming/issues/775)) ([ac10557](https://github.com/oxface/gloaming/commit/ac10557eca0fc2229b669856b5a90fe228a07e58))
* **messaging:** refuse SQL Server keys longer than the tables hold before any SQL ([fd59a13](https://github.com/oxface/gloaming/commit/fd59a136cda4a319205c19625427b3ccb29f5d4b))
* **messaging:** report a null workflow turn as wrong state ([#714](https://github.com/oxface/gloaming/issues/714)) ([94f4cf3](https://github.com/oxface/gloaming/commit/94f4cf36405546b94c1a91a0185287c2cbd1a866))
* **messaging:** report an unreadable SQLite identifier as InvalidDataException ([daa64fd](https://github.com/oxface/gloaming/commit/daa64fd0e9e0e77c894a8e132d2f2d5f7cb9aad8))
* **messaging:** report unreadable contribution and recurrence rows as `InvalidDataException` ([#226](https://github.com/oxface/gloaming/issues/226)) ([b7a6f6c](https://github.com/oxface/gloaming/commit/b7a6f6c8d8bcd60e6bf7c0923e43a58d2fda0826))
* **messaging:** report what SQL Server sends after the first row of a read ([6056d27](https://github.com/oxface/gloaming/commit/6056d272a08efd9590bcbad7e2da7c045fa3343f)), refs [#434](https://github.com/oxface/gloaming/issues/434)
* **messaging:** save no tracked change after an EF inbox handler ended its transaction ([e63ea7a](https://github.com/oxface/gloaming/commit/e63ea7a46f7bccbe10fc4e7e29994a28ecf401a1))
* **messaging:** scope inbox dead-letter cursors to their table ([64d864d](https://github.com/oxface/gloaming/commit/64d864d47426df318e2b32186f4a867bd8e66364))
* **messaging:** seek SQL Server inbox deliveries by receipt time and receipt ID ([#378](https://github.com/oxface/gloaming/issues/378)) ([b20655d](https://github.com/oxface/gloaming/commit/b20655da9a3d74f3b167c1cd5b5c799ec2d66efa))
* **messaging:** select eligible SQL Server outbox messages before locking them by ID ([#377](https://github.com/oxface/gloaming/issues/377)) ([b20655d](https://github.com/oxface/gloaming/commit/b20655da9a3d74f3b167c1cd5b5c799ec2d66efa))
* **messaging:** stop a worker quietly when its connection fails during shutdown ([#780](https://github.com/oxface/gloaming/issues/780)) ([b20655d](https://github.com/oxface/gloaming/commit/b20655da9a3d74f3b167c1cd5b5c799ec2d66efa))
* **messaging:** store every admitted JSON payload in the SQL Server tables ([3ce29fe](https://github.com/oxface/gloaming/commit/3ce29fec53481bbd7d0bc0c7b590c596996c6dc7))
* **messaging:** strip PostgreSQL formatting spaces before forwarding stored JSON payloads ([#340](https://github.com/oxface/gloaming/issues/340)) ([6f7e8df](https://github.com/oxface/gloaming/commit/6f7e8dfb4b1517ca709a43b2ed7f6330bb4d9384))
* **messaging:** take SQL Server's row count beside a trigger that returns rows ([#788](https://github.com/oxface/gloaming/issues/788)) ([4303553](https://github.com/oxface/gloaming/commit/43035531608309d77b9ee74506e6ce17d5abb2f4))
* **messaging:** treat a statement the caller cancelled as a cancellation ([fc770c2](https://github.com/oxface/gloaming/commit/fc770c237f04deb20132767d1024a5e0cc2e47ea))
* **messaging:** write nothing after consumer code ends a step's transaction ([2f3b076](https://github.com/oxface/gloaming/commit/2f3b07679e2e799f368da63c015aa711ce74e201)), refs [#414](https://github.com/oxface/gloaming/issues/414)
* name the parameter and the one cause of argument errors ([6764a72](https://github.com/oxface/gloaming/commit/6764a720672d5e270b24b4342198fd62aea38709))
* omit message and evaluation content from delivery, failure and evaluation record text ([#763](https://github.com/oxface/gloaming/issues/763)) ([b2a2f34](https://github.com/oxface/gloaming/commit/b2a2f34d7fd949328be46445dd86c9e679f1e289))
* **packages:** describe each package by its capability ([4705635](https://github.com/oxface/gloaming/commit/47056357fd855f1b4cec0f95e875a8a72b61d731))
* **persistence:** refuse a tenant-owned query from an unrelated context type ([6bdda9d](https://github.com/oxface/gloaming/commit/6bdda9d3c75d4c1986386627bb7578f2342ca168))
* **reactions:** refuse events no save would dispatch and repeated reactions ([a04a325](https://github.com/oxface/gloaming/commit/a04a325dfb136218e4c835295acb26a2a2d93498))
* report blank identifiers using the grammar diagnostic ([6b2329f](https://github.com/oxface/gloaming/commit/6b2329f6c4a0b97e3ba1fdbf2e31133f3312485c))
* **storage-verification:** accept a stated `BINARY` collation on SQLite ([#789](https://github.com/oxface/gloaming/issues/789)) ([b8f1b22](https://github.com/oxface/gloaming/commit/b8f1b221a101ff3058ed994d2404acaf7d79ad3f))
* **storage-verification:** compare a PostgreSQL column's collation with its schema ([5ffdec5](https://github.com/oxface/gloaming/commit/5ffdec5d190cf104ea6f02269c9782ea491df21a))
* **storage-verification:** compare column names as the database resolves them ([#789](https://github.com/oxface/gloaming/issues/789)) ([b8f1b22](https://github.com/oxface/gloaming/commit/b8f1b221a101ff3058ed994d2404acaf7d79ad3f))
* **storage-verification:** find the names in SQL Server's check and filter texts ([3840e54](https://github.com/oxface/gloaming/commit/3840e54637217fd2232f4a994674bd6ea8057cd1)), refs [#434](https://github.com/oxface/gloaming/issues/434)
* **storage-verification:** refuse a blank expected table script on PostgreSQL ([7263a76](https://github.com/oxface/gloaming/commit/7263a766ca4d0efac7cc10ac94875c256f9a8f87))
* **storage-verification:** report an index that is only hypothetical on SQL Server ([d7a731b](https://github.com/oxface/gloaming/commit/d7a731b278c3aca0331dcc2f02b5c3273734b5af))
* **storage-verification:** report expected columns that SQL Server's catalog holds equal ([5b2d355](https://github.com/oxface/gloaming/commit/5b2d35507d65bb104a1b3f8aef567d6d50646630)), refs [#434](https://github.com/oxface/gloaming/issues/434)
* **storage-verification:** throw the caller's cancellation from a table verification ([3b1ef0d](https://github.com/oxface/gloaming/commit/3b1ef0d7cecf5e41eed1540675e1637cf9d7553b))
* **tenancy:** accept an internationalized subdomain ([#473](https://github.com/oxface/gloaming/issues/473)) ([9ae2a70](https://github.com/oxface/gloaming/commit/9ae2a7032290ddb19b7d1280e1b137e87f44864f))
* **tenancy:** compare tenant settings under the PostgreSQL C collation when joining a transaction ([#214](https://github.com/oxface/gloaming/issues/214)) ([798a922](https://github.com/oxface/gloaming/commit/798a922c79e825aa3633a2942d6c8c01d9d56a7d))
* **tenancy:** fail a request whose routing skips the tenant ([#161](https://github.com/oxface/gloaming/issues/161)) ([b2a2f34](https://github.com/oxface/gloaming/commit/b2a2f34d7fd949328be46445dd86c9e679f1e289))
* **tenancy:** keep the first tenant context when error handling runs the pipeline again ([#268](https://github.com/oxface/gloaming/issues/268)) ([b2a2f34](https://github.com/oxface/gloaming/commit/b2a2f34d7fd949328be46445dd86c9e679f1e289))
* **tenancy:** name the ownership context member in the model without an assembly version ([#310](https://github.com/oxface/gloaming/issues/310)) ([3c1b12a](https://github.com/oxface/gloaming/commit/3c1b12ab097de04ca7ad59f706163f920ac03d5d))
* **tenancy:** refuse a NUL or blank name before it reaches a row security statement ([#822](https://github.com/oxface/gloaming/issues/822)) ([237c991](https://github.com/oxface/gloaming/commit/237c991dd31ae3b62c9fcd286865e55ecf36be14))
* **tenancy:** refuse a row security name longer than 63 UTF-8 bytes ([#545](https://github.com/oxface/gloaming/issues/545)) ([ad0ab03](https://github.com/oxface/gloaming/commit/ad0ab030da0fd03bd7183bde1fd46f08f3ef2e62))
* **tenancy:** refuse an ended transaction by name when applying row security ([9b2b1e1](https://github.com/oxface/gloaming/commit/9b2b1e1fa328fd4531cd35741ef3892d9d58ffa6))
* **tenancy:** refuse commit and rollback by a context bound to an adopted row security transaction ([#214](https://github.com/oxface/gloaming/issues/214)) ([798a922](https://github.com/oxface/gloaming/commit/798a922c79e825aa3633a2942d6c8c01d9d56a7d))
* **tenancy:** report an unconfirmed row security deployment commit with `TenantRlsCommitNotConfirmedException` ([#672](https://github.com/oxface/gloaming/issues/672)) ([798a922](https://github.com/oxface/gloaming/commit/798a922c79e825aa3633a2942d6c8c01d9d56a7d))
* **tenancy:** return the options from UseTenantSubdomainHosts ([4306c91](https://github.com/oxface/gloaming/commit/4306c91aac2442d329bf2482ae544ffc058bcf50)), refs [#630](https://github.com/oxface/gloaming/issues/630)
* **tenancy:** return the subdomain candidate in lower case ([#452](https://github.com/oxface/gloaming/issues/452)) ([b2a2f34](https://github.com/oxface/gloaming/commit/b2a2f34d7fd949328be46445dd86c9e679f1e289))
* **tenancy:** throw `InvalidOperationException` when tenant resolution replaces the request principal ([#237](https://github.com/oxface/gloaming/issues/237)) ([b2a2f34](https://github.com/oxface/gloaming/commit/b2a2f34d7fd949328be46445dd86c9e679f1e289))


### Performance Improvements

* **agents:** read no parent payload when creating a checkpoint ([2fd9aff](https://github.com/oxface/gloaming/commit/2fd9aff7c61865793d2bd92afb014509667b2bc0))
* **eventsourcing:** read the stream header and inline state in one statement ([#269](https://github.com/oxface/gloaming/issues/269)) ([b8b4e70](https://github.com/oxface/gloaming/commit/b8b4e70c039fcc957e434525151e9c4a15f28cbb))
* **eventsourcing:** seek feed reads to the cursor's position ([#357](https://github.com/oxface/gloaming/issues/357)) ([1b8798d](https://github.com/oxface/gloaming/commit/1b8798df0e4f93fa50a7d1c0a643a527deb3b0fb))
* **eventsourcing:** use time-ordered event ids ([#269](https://github.com/oxface/gloaming/issues/269)) ([b8b4e70](https://github.com/oxface/gloaming/commit/b8b4e70c039fcc957e434525151e9c4a15f28cbb))
* **json:** admit a JSON value with one copy of its text ([#258](https://github.com/oxface/gloaming/issues/258)) ([6f7e8df](https://github.com/oxface/gloaming/commit/6f7e8dfb4b1517ca709a43b2ed7f6330bb4d9384))
* **messaging:** bound outbox claims and inbox selection by the statement clock ([#291](https://github.com/oxface/gloaming/issues/291)) ([a4e8c13](https://github.com/oxface/gloaming/commit/a4e8c139bf610324c1f3834a1b001c7d8a79f390))
* **messaging:** claim and complete an outbox batch in one command on SQL Server ([6d05f88](https://github.com/oxface/gloaming/commit/6d05f8867a98490f4ed65e0f6e3cb0198965d77c))
* **messaging:** claim and complete an outbox batch in one statement on PostgreSQL and SQLite ([5c4f4f1](https://github.com/oxface/gloaming/commit/5c4f4f115f98127725c84ba83afd267ab600ee3a)), refs [#434](https://github.com/oxface/gloaming/issues/434)


### Code Refactoring

* align five public names with their siblings ([d359219](https://github.com/oxface/gloaming/commit/d359219a07f05a8a681765d782304290c579491e))
* **efcore:** run every save capability through the save coordinator only ([#302](https://github.com/oxface/gloaming/issues/302)) ([a04a325](https://github.com/oxface/gloaming/commit/a04a325dfb136218e4c835295acb26a2a2d93498))
* **evaluations:** take targets and checks as named interfaces ([#359](https://github.com/oxface/gloaming/issues/359)) ([b2a2f34](https://github.com/oxface/gloaming/commit/b2a2f34d7fd949328be46445dd86c9e679f1e289))
* **eventsourcing:** move the store and rebuilder contracts into the core package ([#269](https://github.com/oxface/gloaming/issues/269)) ([b8b4e70](https://github.com/oxface/gloaming/commit/b8b4e70c039fcc957e434525151e9c4a15f28cbb))
* **eventsourcing:** run the feed's own commands on the driver's timeout ([#316](https://github.com/oxface/gloaming/issues/316)) ([1b8798d](https://github.com/oxface/gloaming/commit/1b8798df0e4f93fa50a7d1c0a643a527deb3b0fb))
* **messaging:** move PostgreSQL inbox and outbox storage off EF ([#320](https://github.com/oxface/gloaming/issues/320)) ([b20655d](https://github.com/oxface/gloaming/commit/b20655da9a3d74f3b167c1cd5b5c799ec2d66efa))
* **messaging:** register a built workflow definition ([#281](https://github.com/oxface/gloaming/issues/281)) ([9385e41](https://github.com/oxface/gloaming/commit/9385e41570c1f5f4672a38b968bf320254bd94d5))
* **messaging:** register one inbox failure policy per store ([#365](https://github.com/oxface/gloaming/issues/365)) ([b20655d](https://github.com/oxface/gloaming/commit/b20655da9a3d74f3b167c1cd5b5c799ec2d66efa))
* register storage checks as keyed services ([#655](https://github.com/oxface/gloaming/issues/655)) ([ec3a8a6](https://github.com/oxface/gloaming/commit/ec3a8a671ef551c34f439e33b3d96093c9b7fcaa))
* report cancellation with the caller's token when a database, broker or linked call is cancelled ([#780](https://github.com/oxface/gloaming/issues/780)) ([ec3a8a6](https://github.com/oxface/gloaming/commit/ec3a8a671ef551c34f439e33b3d96093c9b7fcaa))
* report unreadable stored data as `InvalidDataException` in the affected stores ([#659](https://github.com/oxface/gloaming/issues/659)) ([ec3a8a6](https://github.com/oxface/gloaming/commit/ec3a8a671ef551c34f439e33b3d96093c9b7fcaa))
* **skill:** retire the npm skill package; copy the patterns from a release tag ([#285](https://github.com/oxface/gloaming/issues/285)) ([ee9b511](https://github.com/oxface/gloaming/commit/ee9b5115d1e5660fdd413bc011d285557cd064fe))
* **tenancy:** make the tenant check a member of the context ([#767](https://github.com/oxface/gloaming/issues/767)) ([b2a2f34](https://github.com/oxface/gloaming/commit/b2a2f34d7fd949328be46445dd86c9e679f1e289))
* **tenancy:** set the tenant of a transaction through row security only ([#270](https://github.com/oxface/gloaming/issues/270)) ([798a922](https://github.com/oxface/gloaming/commit/798a922c79e825aa3633a2942d6c8c01d9d56a7d))


### Build System

* target net11.0 with EF Core 11 and Npgsql 11 ([#304](https://github.com/oxface/gloaming/issues/304)) ([ec3a8a6](https://github.com/oxface/gloaming/commit/ec3a8a671ef551c34f439e33b3d96093c9b7fcaa))

## [0.3.0](https://github.com/oxface/gloaming/compare/gloaming-v0.2.0...gloaming-v0.3.0) (2026-12-08)


### ⚠ BREAKING CHANGES

* **messaging:** message payloads whose canonical PostgreSQL jsonb text exceeds 1 MiB (1,048,576 bytes) are rejected with JsonException at envelope construction. The limit is a fixed internal constant. Retained rows are not rewritten: find them with octet_length(payload::text) > 1048576 (queries per table in the PostgreSQL messaging README) and drain, dead-letter, cancel or delete them. Over-budget retained due intents and contribution envelopes throw on release or completion until removed.

### Bug Fixes

* **messaging:** bound canonical message payload size at admission ([a866ffb](https://github.com/oxface/gloaming/commit/a866ffbab4adddce3b8e2db7952aae0121539d8f))

## [0.2.0](https://github.com/oxface/gloaming/compare/gloaming-v0.1.2...gloaming-v0.2.0) (2026-12-08)


### ⚠ BREAKING CHANGES

* **agents:** Checkpoint writes deeper than 64 containers now throw before saving. Reduce or externalize nested state; explicitly migrate retained over-depth checkpoints with their owning application serializer.

### Bug Fixes

* **agents:** reject checkpoints beyond retained reader depth ([7e66bf1](https://github.com/oxface/gloaming/commit/7e66bf1739ef20594a369fbf06ae454284b1ecf0))
* **eventsourcing:** scope maintenance evidence to context pool leases ([738698e](https://github.com/oxface/gloaming/commit/738698eafc8d2af385c07275fd5ab8302bff7b98))
* **messaging:** account for unreadable retained inbox deliveries ([8d33e83](https://github.com/oxface/gloaming/commit/8d33e83106284cd3b28ead683ed9865c3a36f1d5))
* **messaging:** isolate inbox provider faults from envelope failures ([5b918ef](https://github.com/oxface/gloaming/commit/5b918ef3efa064d27b33cd650627cfbb6256b9cc))
* **reactions:** preserve separate keyed dispatcher registrations ([df7edde](https://github.com/oxface/gloaming/commit/df7edde9215c89081ae51c24503ea300d7882698))
* **reactions:** reject module tags shared by multiple contexts ([016cc72](https://github.com/oxface/gloaming/commit/016cc72ca72be062b44ad40e3583af3a6c222510))

## [0.1.2](https://github.com/oxface/gloaming/compare/gloaming-v0.1.1...gloaming-v0.1.2) (2026-12-03)


Dependency updates only: Npgsql and Npgsql.EntityFrameworkCore.PostgreSQL 10.0.4, and Microsoft.Extensions.AI.Evaluation 10.11.1.

## [0.1.1](https://github.com/oxface/gloaming/compare/gloaming-v0.1.0...gloaming-v0.1.1) (2026-11-29)


No library changes.

## 0.1.0 (2026-11-28)


First public release

## Changelog

Release Please maintains the reviewed entries for the Gloaming NuGet train here.
Package versions are independent of the
stable CLR assembly identity described in the [compatibility contract](docs/compatibility.md).
