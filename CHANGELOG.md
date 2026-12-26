# Changelog

## [0.4.0](https://github.com/oxface/gloaming/compare/gloaming-v0.3.0...gloaming-v0.4.0) (2026-12-26)


### ⚠ BREAKING CHANGES

* **event-sourcing:** stop catching ArgumentException for wrong event rows, headers, histories or times
* **messaging:** catch InvalidOperationException for a reply or signal to a missing workflow
* where code names an extension class, use its new name from the upgrade page
* **messaging:** stop retained recurring generations and register them again
* **messaging:** name the arguments maxCount and maxExamined of due intents and recurrence
* **messaging:** call RedriveAsync instead of RetryAsync on the dead-letter stores
* **tenancy:** rename AddPostgresTenantRowSecurity to AddPostgresTenantRls and WithRls to HasRls
* **efcore:** register save guards with AddAuditSaveGuard and AddTenantOwnershipSaveGuard
* **efcore:** use the names HasSaveCapability, AddSaveCapability and SaveCapabilityPhase
* **efcore:** rename ConfigureGloamingCapabilities to UseGloamingSaveCoordinator
* **eventsourcing:** catch OperationCanceledException, not EF's exception, for a cancelled read/rebuild
* **agents:** catch OperationCanceledException, not EF's exception, for a store call you cancel
* **tenancy:** change Gloaming.Persistence.* package references and usings to Gloaming.Tenancy.*
* **efcore:** end a transaction through its EF context; reads refuse one that ended underneath EF
* **eventsourcing:** Don't open the context's connection in the scope you give AggregateRegenerator.
* **messaging:** pass the set's key and the contributor ID to new ContributionConflictException()
* **command-receipts:** pass the receipt key to new CommandReceiptConflictException()
* **agents:** catch InvalidOperationException when a session's history snapshot is missing
* **agents:** catch InvalidDataException when a stored checkpoint or history is unreadable
* **messaging:** catch InvalidDataException when a workflow reply's payload is not valid
* **messaging:** catch InvalidDataException when a workflow's stored values are unreadable
* **eventsourcing:** catch InvalidDataException when a feed's stored cursor or event is unreadable
* **messaging:** Log what DispatchNextAsync and ProcessNextAsync throw if you call them yourself.
* Add a migration for agent and conversation tables: columns are now snake_case.
* **eventsourcing:** derive an inline store from InlineStateEventStore; give its constructor the mapping
* **messaging:** read ContributionSetDefinition.Expected as IReadOnlyList, not ReadOnlyCollection
* **messaging:** rename Messaging spans and metric tags in dashboards, see the Messaging README
* **messaging:** pass the inbox processor a TimeSpan retryDelay, not InboxProcessingOptions
* **messaging:** set options by name: new() { LeaseDuration = lease, RetryDelay = delay }
* **eventsourcing:** Pass the final storage options in one call; a differing second call now throws.
* **persistence:** Shorten row security schema, table and column names to at most 63 UTF-8 bytes.
* **eventreactions:** Use AddDbContext with scoped options, not a pool or factory, for event reactions.
* **persistence:** Call AddPostgresTenantRowSecurity once per context type; a second call now throws.
* **actor-identity:** Call AddHttpActorContext once, and register no actor resolver before it.
* **tenancy:** Register HTTP tenancy once; a second call or an earlier resolver now throws.
* **eventsourcing:** Register each aggregate's event store and rebuilder once; a second call now throws.
* **persistence:** Migrate contexts that use AddPostgresTenantRowSecurity with options built by hand.
* **efcore:** Register save capabilities after AddDbContext if interceptors add or edit rows.
* **messaging:** use the recurrence in Gloaming.Messaging.Postgres and pass a calendar and policy.
* **messaging:** use the OutgoingMessage constructor for a message without trace context
* **messaging:** call each Messaging registration once per store; a second call now throws
* **messaging:** alert on worker error logs; a failed scoped factory no longer stops the host.
* **messaging:** check a retention cutoff yourself; a future one deletes all completed work.
* **messaging:** use FailureDecision, DeadLetterQuery/Page/RedriveResult; Retried is now Redriven.
* **messaging:** import Gloaming.Messaging instead of Gloaming.Messaging.Workflows
* **messaging:** remove Gloaming.Messaging.Workflows.EntityFrameworkCore; use CreateWorkflowTableSql
* **messaging:** pass the transaction to IWorkflow; register Add{Postgres,SqlServer,Sqlite}Workflow
* set maxPayloadBytes on EfConversationTranscript to append payloads over 1 MiB
* **agents:** Pass an IDbContextFactory to the agent stores and save your own changes yourself.
* **conversations:** Pass an IDbContextFactory to EfConversationTranscript and save your own changes.
* **messaging:** Add a migration for the workflow table: snake_case columns and check constraints.
* **messaging:** Reference Gloaming.Messaging.EntityFrameworkCore directly if your code uses it.
* **messaging:** Remove AddWorkflowValidation, and run each workflow turn in a fresh DbContext.
* **messaging:** Reference Gloaming.EntityFrameworkCore directly if your code uses it.
* **auditing:** pass AuditEntry's outcome after details, or omit it when it is "accepted".
* **messaging:** Recreate due-intent, contribution and recurrence tables and pass a DbTransaction.
* **eventsourcing:** add Gloaming.EntityFrameworkCore yourself to call ConfigureGloamingCapabilities
* **command-receipts,messaging:** reference Microsoft.Data.SqlClient or Microsoft.Data.Sqlite in your own project.
* **actoridentity:** write RequireIdentifiedActor().Id without !; for an Actor, read ActorContext.Actor
* name EvaluationRunner.RunAsync's cancellationToken; make TimeProvider a singleton.
* **messaging:** import the Gloaming.Messaging namespace for AddInboxHandler, AddInboxFailurePolicy and AddOutboxFailurePolicy.
* **eventsourcing:** ProjectionTurnStatus, ActivationStatus and AggregateRegenerationStatus lose Failed, Cancelled and Indeterminate. The EF projection runner and the aggregate regenerator throw the original exception for a failure, OperationCanceledException for cancellation before commit, and CommitNotConfirmedException when the commit was not acknowledged. ProjectionTurnResult.Error, ActivationResult.Error and AggregateRegenerationResult.Error are renamed CleanupFailure and hold only what cleanup threw after an acknowledged commit. A Conflict regeneration result no longer carries the last save failure, and a cleanup failure after an outcome that committed nothing is thrown.
* InboxFailureAccountingException and OutboxFailureAccountingException no longer derive from AggregateException: catch them by type, and read InnerException (also ProcessingFailure or PublicationFailure) and AccountingFailure instead of InnerExceptions. InboxMessageConflictException and StreamVersionMismatchException derive from InvalidOperationException, so an earlier catch of that type now handles them. EventDecodingException.Failure and EventHistoryException.Failure are renamed Reason.
* **messaging:** the Messaging Hosting inbox and outbox workers no longer fault on InboxFailureAccountingException, OutboxFailureAccountingException or OutboxCompletionException, nor on a failed inbox commit after the step returned FailureRecorded. They log the exception (critical for the three types, error for the commit), wait FailureDelay and poll again, so the host keeps running. A delivery whose accounting stays broken runs its handler once per FailureDelay without consuming its failure budget, and while outbox completion stays broken the worker publishes each eligible message and republishes it after its lease expires; alert on the critical entries instead of on the host's exit.
* **messaging:** Messaging keys and failure codes that end in a space, and keys or codes with NUL or an unpaired surrogate or longer than 256 (keys) or 128 (codes) UTF-16 code units, are refused with ArgumentException before any SQL on every database, and envelopes refuse such route and producer keys. ArgumentException.ParamName is the caller's parameter (routeKey, subscriptionKey, producerKey, failureCode, options), never message, route, tenant or code. MessagingFailureRules.IsCode is replaced by AdmitCode(code, paramName), and an invalid policy code fails accounting with the ArgumentException as InnerException. InboxProcessor<TStore>.RequireStep(DbTransaction) loses its subscriptionKey parameter; the base admits the key itself. SQLite intake treats a payload that differs only in property order, escapes or number spelling as AlreadyReceived instead of throwing InboxMessageConflictException. The outbox column destination is renamed route_key on PostgreSQL, SQL Server and SQLite. The PostgreSQL outbox pending index is (available_at, queued_at, message_id). The SQL Server inbox has a NONCLUSTERED primary key, a clustered ix_received index and nvarchar(256) keys, and the SQL Server outbox route_key is nvarchar(256). Tables created from earlier DDL must be recreated; Gloaming migrates no data.
* **persistence:** AddTenantOwnershipValidation<TContext, TKey>(requireTenant) is replaced by AddTenantOwnershipValidation<TContext>(); remove the selector and the key type argument. The guard no longer reports InvalidConfiguration for a registration whose key type differs from an ownership property's type, because the registration names no key type.
* **efcore:** TryAddGloamingCapability<TContext>(key, phase, execute, executeAsync) is replaced by ISaveCapability<TContext> and TryAddGloamingCapability<TContext, TCapability>(lifetime). Registering the same capability type again for a context is ignored; a second capability type with a key the context already has now fails every save of a model that declares a capability, instead of being ignored. StagedParticipation's constructor takes an IParticipationRules<TProposal>, and ParticipationScope.Verify() and VerifyAsync(cancellationToken) take no rules delegate. The PropertyComparison delegate is replaced by IPropertyComparison in ParticipantValues.Matches, ParticipantValues.MatchesExceptGenerated and StoredParticipant.Comparison. PartitionedRecords.ValidateTracked is no longer public: AddPartitionedRecordsValidation registers that guard.
* **eventsourcing:** Gloaming.EventSourcing.EntityFrameworkCore.Postgres is replaced by Gloaming.EventSourcing.Postgres (references Npgsql, not EF) and the optional Gloaming.EventSourcing.Sqlite. FeedCursor, FeedLimits, FeedPage, FeedEvent, FeedEventTooLargeException, EventFeedLocation, EventFeedSource and ProjectionGeneration move to the Gloaming.EventSourcing namespace and package. EventFeedSource takes its captured columns (EventFeedColumn, EventFeedColumnType); the envelope holds only the declared columns in the canonical rendering instead of the whole row, and installation checks each column's type. EventFeedInstallation.Create is PostgresEventFeedSchema.Create. PostgresEventFeed<TContext> is the non-generic PostgresEventFeed, whose ReadAsync, ProjectNextAsync and ActivateAsync run on the caller's connection and ReadCommitted Npgsql transaction; ProjectionRunner<TContext> in Gloaming.EventSourcing.EntityFrameworkCore owns the EF turn and takes the IProjection<TContext> that ProjectionGeneration<TContext> used to carry. ProjectionGeneration is non-generic. ProjectionStatus and ProjectionResult are ProjectionTurnStatus and ProjectionTurnResult for turns and ActivationStatus and ActivationResult for activation. FeedCursor.Parse throws FormatException for a value that is not a v1 cursor. The key-column rule message is "Use one to eight distinct key columns.". Gloaming.EventSourcing.EntityFrameworkCore now references Gloaming.EntityFrameworkCore. The feed's stored format changed: install the feed afresh.
* **messaging:** AddOutboxWorker<TStore>(options) and AddInboxWorker<TStore>(subscriptionKey, options) take no delegate; register an IOutboxConnectionSource<TStore> or IInboxTransactionSource<TStore> for the store, for a context-backed store services.AddScoped<IOutboxConnectionSource<TContext>, EfOutboxConnectionSource<TContext>>() and services.AddScoped<IInboxTransactionSource<TContext>, EfInboxTransactionSource<TContext>>(). Worker startup now fails when the source is missing. EfMessaging.ProcessInTransactionAsync and the static EfMessaging.OpenDispatchConnectionAsync<TContext>(IServiceProvider, CancellationToken) are removed; the DbContext extension OpenDispatchConnectionAsync stays. Gloaming.Messaging adds IOutboxConnectionSource<TStore>, IInboxTransactionSource<TStore> and IInboxTransaction.
* **messaging:** InboxProcessor<TStore> and the PostgreSQL, SQL Server and SQLite inbox processors take IInboxFailurePolicy<TStore>? failurePolicy instead of a Func<string, IInboxFailurePolicy?> failurePolicies lookup. AddInboxFailurePolicy<TStore, TPolicy>() takes no subscription key and registers one unkeyed scoped policy per store; a second registration for the store throws. The Add*InboxProcessor registrations resolve that policy once per processor instead of a keyed policy per failure, so a store that registered several keyed policies must merge them into one that switches on InboxFailure.SubscriptionKey. A null decision fails accounting with the decision rules' message ("An inbox failure policy must select nonnegative delayed retry or dead-letter state.") instead of "An inbox failure policy returned no decision.".
* **messaging:** Gloaming.Messaging adds IDeadLetter, DeadLetterPosition and DeadLetterPage<TItem>. DeadLetterPageRequest.After is a DeadLetterPosition? instead of a (DateTimeOffset DeadLetteredAt, Guid MessageId)? tuple, and Page<TItem>(observed) requires TItem : IDeadLetter, takes no position delegate and returns DeadLetterPage<TItem> (Items, NextCursor) instead of an (Items, Continuation) tuple.
* **command-receipts:** CommandReceiptStore.AcquireAsync and RetainAsync throw ArgumentException for comparison input over 1,048,576 UTF-8 bytes, and the CommandReceiptContent constructor throws it for such a payload. Pass a digest of larger input and retain a reference to a larger result. A receipt already stored with larger text is not migrated: AcquireAsync refuses its input, or throws ArgumentException when it reads back its larger result.
* **messaging:** WorkflowTurn<TState>.Request, .Complete and .WaitForInput are no longer public. Call WorkflowTurn.Request(state, command, continueAt), WorkflowTurn.Complete(state) or WorkflowTurn.WaitForInput(state, continueAt). A target-typed new(...) state argument needs its type written out, because inference has no target type.
* **messaging:** RabbitMqSession.OpenAsync(Action<ConnectionFactory>, RabbitMqSessionOptions, CancellationToken) is replaced by OpenAsync(ConnectionFactory factory, TimeSpan connectionCloseTimeout, ILogger? logger = null, CancellationToken cancellationToken = default). RabbitMqSessionOptions is removed: set ContinuationTimeout on the factory yourself. The session no longer creates its own factory, so the passed factory is used as configured. ObserveTerminalShutdown(CancellationToken, Action<ShutdownEventArgs>, ILogger?) is removed: await WaitForTerminalShutdownAsync(intentionalStop) and stop the host after it returns; it throws InvalidOperationException on a recovery-enabled session. The logger moves to OpenAsync and records terminal, blocked and unblocked states on nonrecovering sessions until disposal.
* **efcore:** AddAgentHistoryValidation, AddAgentCheckpointsValidation and AddConversationTranscriptValidation, and their AgentHistoryCapabilityRegistration, AgentCheckpointsCapabilityRegistration and ConversationTranscriptCapabilityRegistration classes, are removed. Call services.AddPartitionedRecordsValidation<TContext>(partitionKey) once per context instead; a missing registration now names the partitioned-records capability. The context admits one partition for all three record types. PartitionedRecords.ValidateTracked loses its type parameter and partitionOf selector and checks every tracked IPartitionedRecord. Mapping annotations change from Gloaming:Requires:agent-history, agent-checkpoints and conversation-transcript to one Gloaming:Requires:partitioned-records.
* **agents:** NativeWorkflowExecution.StartAsync, StartWithoutCheckpointsAsync and ResumeAsync throw WorkflowTurnFailedException, with the native exception as InnerException, for a failure reported by a workflow error event or an executor failure event. That includes a checkpoint store's write failure during the turn, such as AgentCheckpointTooLargeException. A report without an exception no longer becomes an InvalidOperationException. Their Action<WorkflowEvent>? observe parameter is replaced by IWorkflowEventObserver? observer.
* **efcore:** a save that the save coordinator fails no longer faults the context, except after a nested save. After a guard's rejection or a cancellation, the same context instance can save again once the cause is fixed. After their own guard fails, due intents, contributions, recurrence and workflows still reject every later save of the lease, now with their own "Dispose failed <capability> operation state before recovery." message; a failed event reaction dispatch still faults the dispatcher. A nested save during the save coordinator now fails with "Nested saving during a capability is unsupported." instead of "Discard a failed capability operation; nested saving is unsupported.", and every later save of the lease fails with it. In Umbrine, OpeningPreparationTests and InterviewContentTests no longer need a fresh scope after an expected TenantOwnershipException.
* **eventsourcing:** IEventStore.GetForWritingAsync with an expectedVersion the stream doesn't have, EventStore.AppendAsync of an aggregate that expects an existing version for a stream loaded as missing, and InlineStateReader.ReadAsync/Validate for state ahead of the given header throw Gloaming.EventSourcing.StreamVersionMismatchException instead of DbUpdateConcurrencyException. It derives from Exception, so a catch of DbUpdateConcurrencyException or DbUpdateException no longer sees these. EventBatchEncoder's aggregate identity, stream type and version mismatch throws InvalidOperationException.
* **eventsourcing:** ConfigureEventSourcingStorage names its check constraints ck_<StreamsTable>_version, ck_<EventsTable>_stream_version and ck_<EventsTable>_schema_version instead of positive_stream_version, positive_event_version and positive_event_schema. The next `migrations add` of a context that maps these tables drops and re-adds the three constraints.
* **event-sourcing:** the ProjectionGeneration<TContext> constructor's last parameter is IProjection<TContext> projection instead of the Func<TContext, string, FeedPage, CancellationToken, Task> apply delegate. Move the lambda into a class implementing IProjection<TContext>.ApplyAsync with the same four arguments.
* **event-reactions:** EventReactionDispatcher.Dispatch(Func<IEnumerable<PendingEvents>>) and DispatchAsync(Func<IEnumerable<PendingEvents>>, CancellationToken) now take an IPendingEventSource, and EventReactionRegistration.CollectSources(Func<IServiceProvider, TContext, IEnumerable<PendingEvents>>) is replaced by CollectSources<TSource>() where TSource implements IPendingEventSource. Move each collector lambda into a class whose Collect returns the buffers and whose constructor takes the scoped services the lambda resolved.
* **evaluations:** EvaluationRunOptions.FailureObserver is removed. Implement IEvaluationFailureObserver.OnFailure(EvaluationFailure) and pass it as the failureObserver argument of EvaluationRunner.RunAsync. The new optional parameter comes before the cancellation token, so a call that passed the token as the fourth positional argument no longer compiles: name it (cancellationToken: token).
* **evaluations:** the EvaluationTarget<TInput, TOutput> and EvaluationCheck<TInput, TOutput> records are removed. Implement IEvaluationTarget<TInput, TOutput> (Id, Version, Kind, Metadata, ExecuteAsync) and IEvaluationCheck<TInput, TOutput> (Id, Version, EvaluationMetricNames, IsJudge, EvaluateAsync) instead. EvaluationSuite.Checks and the targets of EvaluationRunner.RunAsync take the interfaces. A target's Metadata is required: return an empty dictionary when there is none; a null Metadata now fails the run before any attempt instead of meaning empty.
* **eventsourcing:** remove the ConfigureRequiredInlineState and AddEventStreamValidation calls and regenerate the migration snapshot; a save no longer refuses your own edits of stream, event and inline-state rows.
* **reactions:** EventReactionRegistration.AddReaction<TEvent, THandler>(Func<IServiceProvider, THandler>) is removed. Register THandler with native DI (for example  services.AddScoped(provider => new THandler(...))) and call AddReaction<TEvent, THandler>().
* **actoridentity:** AddHttpActorContext<TResolver>(IServiceCollection, Func<IServiceProvider, IPolicyEvaluator>) is removed. Call AddHttpActorContext<TResolver>() and then register IPolicyEvaluator as an ActorContextPolicyEvaluator around the custom inner evaluator.
* **json:** JsonAdmission.Admit, and so message envelopes, contribution values, event appends and audit details, rejects a number whose positional form is more than 32 characters longer than written, such as 1e36, 1e-36, 1e131071, and double.MaxValue or double.Epsilon as System.Text.Json writes them. Write such values as strings.
* **json:** JsonAdmission.Admit, IncomingMessage, OutgoingMessage, ContributionValue and AuditEntry no longer refuse a large value; the store that writes it does, with JsonException "The <subject> exceeds <n> bytes of JSON text.". The measure is the UTF-8 length of the JSON text as given, so whitespace, escapes and exponent notation count and values PostgreSQL renders compactly can now be refused, while compact numbers PostgreSQL expands are no longer counted at their rendered size. Inbox intake throws that JsonException for a payload beyond the store's budget; classify it as an invalid envelope. Due-intent release and contribution completion enqueue the payload as PostgreSQL renders it, so a payload staged within the default budget whose rendering exceeds the outbox's budget fails that release on every attempt. Store constructors, registrations and EfAudit gain an optional parameter, so callers need a rebuild. The PostgreSQL rendering measure is gone.
* **efcore:** with AutoDetectChangesEnabled set to false, call ChangeTracker.DetectChanges() before your own checks and before saving; Gloaming no longer does it for you.
* **messaging:** PlanAsync no longer throws InvalidOperationException for an observation earlier than the retained one; it plans at the retained observation instead.
* **messaging:** the stored zone fingerprint of every cron generation changes, so a generation registered by an earlier version refuses PlanAsync. Stop it and register a new generation. Interval generations are unaffected.
* **messaging:** expect Published or FailureRecorded, not ClaimLost, from DispatchNextAsync when a publication ends after its lease expired and nobody else claimed the row.
* **messaging:** reference Gloaming.Messaging.Postgres, name each table with a StorageTable, remove ConfigurePostgresOutbox and ConfigurePostgresInbox, and own the tables' DDL and row policies; docs/compatibility.md lists every step.
* **messaging:** import the outbox and inbox contracts from Gloaming.Messaging and pass them your DbTransaction: Enqueue is now EnqueueAsync, handlers take an InboxDelivery (with EF, derive from EfInboxHandler), and the workers are in Gloaming.Messaging.Hosting.
* **eventsourcing:** set Command Timeout in the connection string to bound the event feed's own commands; EF's command timeout no longer applies to them.
* **command-receipts:** replace Gloaming.CommandReceipts.EntityFrameworkCore.Postgres with Gloaming.CommandReceipts.Postgres, pass your DbTransaction to AcquireAsync and RetainAsync, and keep the table in your own migration with its scope column named scope_key.
* **persistence:** declare the setting once with modelBuilder.HasRlsSetting(settingName) and call WithRls() without it.
* target net11.0 with the .NET 11 SDK; move EF Core, Npgsql and ASP.NET Core to 11, Microsoft Agent Framework to 1.29 and Microsoft.Extensions.AI.Evaluation to 11.1; and expect a PostgreSQL serialization failure or deadlock in SaveChanges as DbUpdateConcurrencyException.
* **efcore:** remove the Validate...Changes calls from your save overrides, register each capability your model declares and install ConfigureGloamingCapabilities; docs/compatibility.md lists the registrations.
* **efcore:** pass the registration call's name as the second argument of RequireGloamingCapability.
* **reactions:** call ConfigureEventReactions in the model of every context that raises events, and add each reaction once: IEventSink.Raise and AddReaction throw otherwise.
* **eventsourcing:** add `using Gloaming.EventSourcing;` where you name IEventStore, IAggregateRebuilder, EventAppendResult or AggregateRebuildResult.
* **eventsourcing:** drop the progress argument from AggregateRegenerator.RegenerateAsync, and replace the AddEventStore overload that takes a rebuilder with AddEventStore plus AddAggregateRebuilder.
* **eventsourcing:** read EventAppendResult.RecordedAt for an append's time: with a clock behind the stream, AppendAsync now records the stream's UpdatedAt instead of throwing.
* **eventsourcing:** catch InvalidDataException, not DbUpdateConcurrencyException, from EventStore.GetForWritingAsync when the inline state is ahead of its stream.
* **eventsourcing:** remove your SaveChanges after IAggregateRebuilder.RebuildAsync, call it in your transaction on a context that tracks no entities, and catch DbUpdateException from it when another writer wins.
* **events:** catch EventDecodingException from JsonEventCodec.Deserialize when an upcaster fails, and do not assume its InnerException is a JsonException.
* **eventsourcing:** start test clocks at 1970-01-01 UTC or later: creating a stream with an earlier TimeProvider time throws ArgumentOutOfRangeException.
* **skill:** copy the patterns from a Gloaming release tag, as modular-monolith-patterns/README.md shows, instead of installing the npm package, and delete .gloaming-skill.json.
* **messaging:** add an index for completed rows to your outbox and inbox tables, as PostgresMessagingSchema.CreateOutboxTableSql and CreateInboxTableSql show.
* **messaging:** pass AddWorkflow a built WorkflowDefinition instead of a factory.
* **messaging:** parse DueIntentRecord.Payload, now a string of JSON text instead of a JsonElement, and save after every SuppressAsync: it no longer writes an unreadable occurrence at once.
* **auditing:** the AuditEntry constructor throws ArgumentException, naming the parameter, when source, action, subjectType, subjectKey, outcome, reasonCode or tenantKey is longer than 256 UTF-16 code units or contains NUL or an unpaired surrogate. Previously such text was accepted at construction; NUL and unpaired surrogates then failed at SaveChanges, and long text was stored or failed the subject-timeline index insert.
* **messaging:** IncomingMessage and OutgoingMessage throw ArgumentException, naming the parameter, when producerKey, routeKey, messageName, tenantKey, correlationId or causationId is longer than 256 UTF-16 code units (a surrogate pair counts as two). This applies to inbox intake, outbox enqueue and due-intent and contribution envelopes, and to retained rows rebuilt on readback, which then fail as unreadable envelopes (ADR 0043). The NUL and unpaired-surrogate rejection messages change from "Envelope text cannot contain ..." to "Text cannot contain ...".
* **messaging:** the stored recurrence definition no longer contains the Runtime field, and interval definitions store a null Evaluator. A generation registered by an earlier Gloaming version no longer matches the definition it was registered with, so PlanAsync throws InvalidOperationException for it; stop it and register a new generation. The refusal message now reads "The retained recurrence definition, evaluator or rule version differs. Stop it and explicitly select a new generation."
* **persistence:** Gloaming.Persistence.EntityFrameworkCore.Postgres removes UseTenantRowSecurityMigrations, the MigrationBuilder extensions EnableTenantRowSecurity and DisableTenantRowSecurity, the public TenantColumnType enum and TenantRowSecurityTable.ColumnType (and its constructor parameter). Policies are no longer emitted into EF migrations; deploy them with TenantRowSecurityInventory.ApplyAsync after the migrations, then run VerifyAsync. A database whose policies came from earlier migrations is replaced in place by ApplyAsync, and existing migrations that call the removed helpers no longer compile and must be edited.
* **tenancy:** replace EstablishTenantDatabaseContextAsync with WithRls and UseRls from Gloaming.Tenancy.EntityFrameworkCore.Postgres, or call set_config in your own transaction.
* **messaging:** a second AddPostgresOutboxDispatcher<TDbContext, TPublisher> or AddPostgresInboxProcessor<TDbContext> call for the same context throws InvalidOperationException ("An outbox dispatcher is already registered for this context." / "An inbox processor is already registered for this context.") instead of being ignored. Compose each route-selected publisher in its own container.
* **agents:** EfCheckpointStore.CreateCheckpointAsync throws AgentCheckpointTooLargeException for a checkpoint whose JSON text exceeds 8 MiB of UTF-8, or the new maxCheckpointBytes. The new parameter comes before cancellationToken, so a caller that passes the token positionally as the fourth argument must name it (cancellationToken: token); Umbrine does so at its ten workflow runners and in AgentHistoryPersistenceTests. Assemblies compiled against the old constructor must be recompiled.
* **agents:** EfCheckpointStore.CreateCheckpointAsync and the history store of EfChatHistoryProvider no longer throw InvalidOperationException ("... writes require the caller's transaction.") on a context without a current transaction. They save, and EF commits the write together with every other change that context tracks. A context that relied on the throw to catch a missing transaction now commits those changes.
* **agents:** NativeWorkflowExecution.StartAsync and ResumeAsync now throw the turn's own exception when requesting native cancellation or disposing the run also fails; they used to throw the cancellation callback's AggregateException or the disposal exception. The turn's own exception covers a workflow or executor failure, caller cancellation during the drain, an observer exception, a checkpoint-store exception, and ResumeAsync's request-not-pending InvalidOperationException or a failure sending the response. ResumeAsync now also requests native cancellation after those last two. Both methods now throw OperationCanceledException when the caller's token is cancelled while the run is being disposed after a successful turn, instead of returning the turn's events.
* **aspnetcore:** TenantContextMiddleware.InvokeAsync(HttpContext, IHttpTenantContextResolver, ITenantContextInitializer) is now InvokeAsync(HttpContext), and  ActorContextMiddleware.InvokeAsync(HttpContext, IHttpActorContextResolver, IActorContextInitializer) is now InvokeAsync(HttpContext). UseHttpTenantContext(), UseHttpActorContext() and UseMiddleware<T>() are unaffected; only direct InvokeAsync calls change. A missing resolver or initializer registration now fails on the first request that needs it, instead of on every request.
* **tenancy:** when a request that established a tenant is re-executed by UseExceptionHandler() or UseStatusCodePagesWithReExecute(), the tenant middleware no longer calls the consumer's IHttpTenantContextResolver or IHttpTenantCandidateResolver again. The re-executed endpoint sees the context the first pass established, also in a fresh error scope (CreateScopeForErrors, createScopeForStatusCodePages), where the resolver used to run again for the error path. A Required error endpoint after a tenantless first pass throws TenantRequiredException. Requests whose first pass established nothing are resolved on re-execution as before.
* **persistence:** TenantRowSecurityInventory.VerifyAsync fails a selected table that is partitioned, is a partition, or has an inheritance parent or child, with "<table>: partitioned tables, partitions and inheritance parents or children are unsupported for tenant row security.". Its other checks don't run for that table.
* **persistence:** TenantRowSecurityInventory.VerifyAsync fails a deployment whose runtime login holds TRUNCATE, REFERENCES (on the table or any column) or TRIGGER on a selected table, granted directly, to PUBLIC, with GRANT ALL or to any role the login is a member of. The violation reads "<table>: runtime role <role> holds <privileges>, which row security does not govern.". Grant the runtime login its data privileges by name.
* **json:** JsonAdmission.Admit, and every envelope, contribution, event append and audit entry that admits through it, throws JsonException instead of InvalidOperationException for a value that contains invalid UTF-8. No value that was admitted before is rejected now.
* **messaging:** InboxWorkerOptions and OutboxWorkerOptions are removed. AddOutboxWorker and AddInboxWorker take Gloaming.Messaging.EntityFrameworkCore.Hosting.WorkerPollingOptions, with the same IdleDelay and FailureDelay parameters and bounds.
* **messaging:** IOutboxDispatcher.DispatchNextAsync and IInboxProcessor.ProcessNextAsync no longer throw for a publisher, handler, save or completion failure, or an unreadable retained envelope, whose failure was recorded: they return the new FailureRecorded value of OutboxDispatchResult (4) and InboxProcessingResult (3). An outbox publication failure whose lease had already ended returns ClaimLost. The workers no longer log such a failure a second time or wait FailureDelay after it; with a zero retry delay a failing message is retried at once. Code that caught these exceptions, or asserted on them, checks the result instead.
* **messaging:** The outbox dispatcher cancels the publisher's token after three quarters of OutboxDispatchOptions.LeaseDuration and charges that publication as a failure with a TimeoutException, which the outbox failure policy receives. A publisher that needs longer must be given a longer lease.
* **messaging:** Cancelling DispatchNextAsync after the publisher has returned or thrown no longer interrupts outbox completion or failure accounting: the call waits for them and reports the recorded outcome instead of throwing OutboxCompletionException or OutboxFailureAccountingException around an OperationCanceledException. Cancelling ProcessNextAsync after the inbox handler has thrown no longer interrupts accounting, and cancelling after the handler's save no longer rolls back completion (the call returns Processed). A worker shutdown during these writes waits for them to finish.
* **efcore:** expect InvalidOperationException, not the driver's error or ObjectDisposedException, when staging or saving audits, due intents, contributions, recurrence or workflows after you ended the transaction.
* **messaging:** The provided PostgreSQL inbox column quarantined_at is now dead_lettered_at, and the provided outbox column owner_key is now tenant_key. Before deploying this version, add a consumer migration that renames both columns, and the inbox dead-letter lookup index when EF generated its name from quarantined_at. Update consumer SQL that names the old columns.
* catch InvalidOperationException, not HttpTenantResolutionException, when a tenant resolver replaces the request principal.
* **json:** do not repeat a property name within a JSON object: messages, events, audit details and contribution values that do now throw JsonException.
* **messaging:** catch InvalidDataException, not ArgumentException or JsonException, when PostgresContributionSets or PostgresRecurringIntents reads a damaged stored row.
* **eventsourcing:** catch EventHistoryException, not InvalidDataException, from AggregateRebuilder.RebuildAsync when your IEventHistoryReader returns a gap, a duplicate or events out of order.
* **messaging:** remove any query filter on DueIntentRecord and restrict its rows with PostgreSQL row-level security.
* **agents:** recompile, and pass EfChatHistoryProvider a maxSnapshotBytes if a history snapshot can exceed 8 MiB: a larger one throws AgentHistorySnapshotTooLargeException.
* **persistence:** WithRlsPolicy and EnableTenantRowSecurity add an optional exemptRoles parameter, which changes their compiled signatures. Rebuild consumers against the new package; existing calls keep their source behavior.
* remove NUL characters and unpaired surrogates from messages and events: in JSON they now throw JsonException, in a message's text ArgumentException.
* **persistence:** UseRls adds an optional adoption argument, changing its compiled signature. Rebuild consumers against the new package; existing calls keep their source behavior and still reject adopted transactions by default.
* **messaging:** handle the inbox dead-letter code materialization-failed: a stored row whose envelope can no longer be read goes there instead of being retried.
* **agents:** register AddPartitionedRecordsValidation for each context that maps agent history, checkpoints or transcripts, and add a migration that limits the history and checkpoint ids to 200 characters.
* **auditing:** AuditEntry throws JsonException when Details nests more than 64 JSON containers or exceeds 1 MiB of canonical JSON. Selecting Gloaming.Auditing.EntityFrameworkCore now also restores Gloaming.Json.
* **eventsourcing:** IInlineStateRecord no longer declares StreamId. Rows that implement it implicitly keep their own key property and need no change; remove explicit `IInlineStateRecord.StreamId` implementations and read the row's own key property instead of reading StreamId through the interface.

### Features

* **actoridentity:** register the actor context with AddActorContext ([34709f2](https://github.com/oxface/gloaming/commit/34709f2fb8bf3c53d4a538fba6485201c09b5199))
* **actoridentity:** return a non-null identity from RequireIdentifiedActor ([40f571b](https://github.com/oxface/gloaming/commit/40f571b45307d478fb090ca442af7189b1a47c08))
* **agents:** bound each agent checkpoint to 8 MiB ([6415317](https://github.com/oxface/gloaming/commit/6415317f33dca67b26be321c81cb63fec50a03c7))
* **agents:** let the checkpoint and history stores write without a transaction ([39e687f](https://github.com/oxface/gloaming/commit/39e687f79e9c309762271ccc6e89021ac26929ae))
* **agents:** register AI store guards with the save coordinator ([4263507](https://github.com/oxface/gloaming/commit/4263507b3b2e2025e1f6e97933d6206e1665229a))
* **agents:** throw WorkflowTurnFailedException for reported workflow failures ([22b28ea](https://github.com/oxface/gloaming/commit/22b28ead0380df8f5f2f05f94ae15b7ee5687410))
* **auditing:** make AuditEntry's outcome optional ([53d27ea](https://github.com/oxface/gloaming/commit/53d27eae4d4ecba2b9018854570ffcf1b2450410))
* **command-receipts:** bound comparison input and result payloads at 1 MiB ([06ecee7](https://github.com/oxface/gloaming/commit/06ecee731135f278c9ccf3e348e9c249bb0be8f2))
* **command-receipts:** map the PostgreSQL table for EF migrations ([f1b4f46](https://github.com/oxface/gloaming/commit/f1b4f46d13897b7474c0d50fffd778cafe874311)), refs [#679](https://github.com/oxface/gloaming/issues/679)
* **command-receipts:** map the SQL Server table for EF migrations ([6924213](https://github.com/oxface/gloaming/commit/69242136bbe9dad9479379c9a79b7d230d434f36)), refs [#679](https://github.com/oxface/gloaming/issues/679)
* **command-receipts:** map the SQLite table for EF migrations ([3d2df32](https://github.com/oxface/gloaming/commit/3d2df327b81cdfa30f90a9a0208c637c45be0c60)), refs [#679](https://github.com/oxface/gloaming/issues/679)
* **command-receipts:** name the constraints of the SQL Server table ([bf8680c](https://github.com/oxface/gloaming/commit/bf8680c867969dd7dc694253657fa86802033ed8)), refs [#679](https://github.com/oxface/gloaming/issues/679)
* **command-receipts:** name the format version check of the SQLite table ([249c9a2](https://github.com/oxface/gloaming/commit/249c9a2c5c694ceae751c1ca421d0acc1454dcbe)), refs [#679](https://github.com/oxface/gloaming/issues/679)
* **command-receipts:** name the key in a receipt conflict ([e986bba](https://github.com/oxface/gloaming/commit/e986bbab9860eeae03fe7f30024325960efdc0dc))
* **command-receipts:** run receipts on the caller's transaction on three databases ([#314](https://github.com/oxface/gloaming/issues/314)) ([b694d4f](https://github.com/oxface/gloaming/commit/b694d4f455fdd9b0b8d0873b86c3f1c5e14bdaab))
* **command-receipts:** verify and register receipt tables ([c80c14b](https://github.com/oxface/gloaming/commit/c80c14bc44ddc408ef2a60fded351c313e6108f2))
* **efcore:** add StoredParticipants to verify unchanged staged rows against their stored values ([#248](https://github.com/oxface/gloaming/issues/248)) ([78b8042](https://github.com/oxface/gloaming/commit/78b80426859dcf78f60561fa244a30c99d031a17))
* **efcore:** add the public staged-participation API and adopt it in Messaging ([9370dfe](https://github.com/oxface/gloaming/commit/9370dfe2d54e7e96d7c3ebcc42d54bf22c874ec8))
* **efcore:** install the save coordinator with a capability's registration ([2b58403](https://github.com/oxface/gloaming/commit/2b584036839e82ef61641b0057ad3bcba7ba4935))
* **efcore:** move UseSqliteStrictTables to a package of its own ([1a3866e](https://github.com/oxface/gloaming/commit/1a3866e2c85c7b2809ace5fc696546f5d698fcbb)), refs [#679](https://github.com/oxface/gloaming/issues/679)
* **efcore:** name the registration in each save-capability requirement ([a04a325](https://github.com/oxface/gloaming/commit/a04a325dfb136218e4c835295acb26a2a2d93498))
* **efcore:** register agent history, checkpoints and transcripts with one partition guard ([113b46d](https://github.com/oxface/gloaming/commit/113b46d1e530b38c2b2393be543cf8e762f47a62))
* **efcore:** register save capabilities and participation rules as interfaces ([288e4b9](https://github.com/oxface/gloaming/commit/288e4b97e0ff4c6266dea596f36eb1f1b787bd96))
* **efcore:** share one append-only partition rule for agent and conversation stores ([a04a325](https://github.com/oxface/gloaming/commit/a04a325dfb136218e4c835295acb26a2a2d93498))
* **evaluations:** pass each stopped attempt's exception to an optional observer ([4eb8adb](https://github.com/oxface/gloaming/commit/4eb8adb9131894db6f5df8cf73d9c5e66ac25551))
* **eventsourcing:** classify a lost stream race without constraint names ([b8b4e70](https://github.com/oxface/gloaming/commit/b8b4e70c039fcc957e434525151e9c4a15f28cbb))
* **eventsourcing:** classify lost stream inserts with the database's unique-violation rule ([6a90643](https://github.com/oxface/gloaming/commit/6a906436f0ef6d8f4252fae5b407380b1097263a))
* **eventsourcing:** name the stream or projection in version and commit failures ([35cdf53](https://github.com/oxface/gloaming/commit/35cdf537577f4e7cdfe28ec5051b7297adfe7c82))
* **eventsourcing:** neutral committed feed contract with PostgreSQL and SQLite packages ([857eb39](https://github.com/oxface/gloaming/commit/857eb390939463ee5f13a7908d4aaec37da145c0))
* **eventsourcing:** report a stale stream version with StreamVersionMismatchException ([004fbb2](https://github.com/oxface/gloaming/commit/004fbb29ed015e00c68fa60d08a24deb2a51a7e3))
* **eventsourcing:** throw failures and cancellation from owned operations ([1246317](https://github.com/oxface/gloaming/commit/1246317ab0de92c88b78cce31b486128522d66a8))
* give public exceptions one constructor, base and reason convention ([f18e55f](https://github.com/oxface/gloaming/commit/f18e55f7c58802c52cf294af63b4bbdf8217c931))
* **json:** add JsonbRendering.Compact for handing on rendered JSONB values ([6ff0da6](https://github.com/oxface/gloaming/commit/6ff0da6c34491937176c956478e7c9678d640b07))
* **json:** add TextAdmission for text bound to PostgreSQL text columns ([71a409a](https://github.com/oxface/gloaming/commit/71a409a2cf488693afd3b476a36277ca4ac04d78))
* **json:** bound how much longer a number renders than its JSON text ([c1fb476](https://github.com/oxface/gloaming/commit/c1fb476c21590fa236aa7525ef6a6587e9dcde5e))
* let receipt stores and transcripts set how much text they keep ([46f7b67](https://github.com/oxface/gloaming/commit/46f7b67fed6878140f20b4a0d794d81058375b74))
* **messaging:** add Gloaming.Messaging.Kafka with the envelope mapping ([54fea44](https://github.com/oxface/gloaming/commit/54fea444ea6761bbdfbd82d0b1ace993d17f6a2a))
* **messaging:** add SQL Server outbox and inbox storage ([#324](https://github.com/oxface/gloaming/issues/324)) ([c3a9fd0](https://github.com/oxface/gloaming/commit/c3a9fd005f155583d9055f3fa35c5e7cb5422d5b))
* **messaging:** add SQLite outbox and inbox storage ([#323](https://github.com/oxface/gloaming/issues/323)) ([e660e02](https://github.com/oxface/gloaming/commit/e660e020aefbc403c5c957493cb909db48f8ef7a))
* **messaging:** add the table script for workflows to each storage package ([7f84159](https://github.com/oxface/gloaming/commit/7f8415969f46ee6840c9a1abd361dbbf449a9e9c)), refs [#495](https://github.com/oxface/gloaming/issues/495)
* **messaging:** admit a zero inbox retry delay, as the outbox does ([bf81614](https://github.com/oxface/gloaming/commit/bf816145ab7c67ad6ee38b83ba235d01f035a577))
* **messaging:** create workflow turns through a non-generic WorkflowTurn ([6231819](https://github.com/oxface/gloaming/commit/62318198a82e31f5aaf60041073f9cf4eac08a62))
* **messaging:** delete released and cancelled due intents in bounded batches ([371472c](https://github.com/oxface/gloaming/commit/371472c14050de244bf4b810457f3892f635054d))
* **messaging:** expose the RabbitMQ session's connection ([12004ab](https://github.com/oxface/gloaming/commit/12004ab89adeb482bce8c90bc0957ba626f36830))
* **messaging:** map message envelopes to AMQP properties in the RabbitMQ package ([71fbb13](https://github.com/oxface/gloaming/commit/71fbb131b2bce1261e6d43d23fc4d8d01a9a168a))
* **messaging:** map the PostgreSQL tables for EF migrations ([76229d6](https://github.com/oxface/gloaming/commit/76229d63d95045c4a629977bba5500ba41c17a1a))
* **messaging:** map the retention indexes and bound candidate selection by the statement clock ([#291](https://github.com/oxface/gloaming/issues/291)) ([a4e8c13](https://github.com/oxface/gloaming/commit/a4e8c139bf610324c1f3834a1b001c7d8a79f390))
* **messaging:** map the SQL Server tables for EF migrations ([50c726c](https://github.com/oxface/gloaming/commit/50c726c4a7253f374f26439db4ea6ba62afed779))
* **messaging:** map the SQLite tables for EF migrations ([c317927](https://github.com/oxface/gloaming/commit/c31792783f9609fe5a7600e1b4edec124d3df60d))
* **messaging:** move recurrence into the core and storage packages, with cron on its own ([562dad2](https://github.com/oxface/gloaming/commit/562dad280558babc588d7a62b99ec37afe997984))
* **messaging:** move the continuation runner contract into Gloaming.Messaging ([326e145](https://github.com/oxface/gloaming/commit/326e1452ea70a09d0b4d2dc82ba89660bc3048ea))
* **messaging:** name spans, tags and units by the telemetry rule ([0183fb0](https://github.com/oxface/gloaming/commit/0183fb06ce380a9a5bdbbaf4bec1f75f005c1477)), refs [#403](https://github.com/oxface/gloaming/issues/403)
* **messaging:** name the constraints of the SQL Server tables ([9df2bb9](https://github.com/oxface/gloaming/commit/9df2bb9d311bb515836a1ba14acbeefde0f4ae08))
* **messaging:** name the set and contributor in a contribution conflict ([e16462a](https://github.com/oxface/gloaming/commit/e16462aa6d3105eb20e3eb32b8dd350469014988))
* **messaging:** open RabbitMQ sessions from a native factory and await terminal shutdown ([fd323ea](https://github.com/oxface/gloaming/commit/fd323ead4934934923a71c0c9bc24da93d0a399e))
* **messaging:** public instrumentation for transports and providers ([6ffab76](https://github.com/oxface/gloaming/commit/6ffab761a0e3e38824c92f9241238d8209d3c56d))
* **messaging:** register inbox handlers and failure policies from Gloaming.Messaging ([7f39496](https://github.com/oxface/gloaming/commit/7f39496ad697db31bf5f2eb045925c9f7040796f))
* **messaging:** register the EF connection and transaction sources ([eec5a49](https://github.com/oxface/gloaming/commit/eec5a494de3d849c63f0274e613e83b92d82f0f1))
* **messaging:** return FailureRecorded for failures already accounted ([5c38d09](https://github.com/oxface/gloaming/commit/5c38d09fff22b26ea6073f90a7468b134f4d5e8e))
* **messaging:** share dead-letter page admission between storage packages ([c3a9fd0](https://github.com/oxface/gloaming/commit/c3a9fd005f155583d9055f3fa35c5e7cb5422d5b))
* **messaging:** share store option rules across storage packages ([c3a9fd0](https://github.com/oxface/gloaming/commit/c3a9fd005f155583d9055f3fa35c5e7cb5422d5b))
* **messaging:** store due intents and contribution sets on SQLite ([16c9066](https://github.com/oxface/gloaming/commit/16c906601216fadb65d5b725c32a571b0e630f6c))
* **messaging:** store recurring generations on SQLite ([b19bc93](https://github.com/oxface/gloaming/commit/b19bc93d065c836a7c9738495d71198d6e78df06))
* **messaging:** verify all registered storage with one call ([cb3d254](https://github.com/oxface/gloaming/commit/cb3d254169b4993c75dc3d83d0b6f6e2062bf9ef))
* **messaging:** verify enqueued outbox rows through the shared stored reads ([#249](https://github.com/oxface/gloaming/issues/249)) ([1c5a90e](https://github.com/oxface/gloaming/commit/1c5a90ebe51dd14d60d48d3232cfab49d24b47b8))
* **messaging:** verify live tables against the DDL text ([77c1257](https://github.com/oxface/gloaming/commit/77c1257537b6423f530af78e841d7127bbaa4267))
* **messaging:** wait on PostgreSQL for a workflow start that has not committed ([9f5701a](https://github.com/oxface/gloaming/commit/9f5701abea316002e608cc53fe6445671c544294))
* **messaging:** write a workflow turn with SQL on the caller's transaction ([f3508ca](https://github.com/oxface/gloaming/commit/f3508ca8fdb8a662348de8844ec5f956d65570c7)), refs [#495](https://github.com/oxface/gloaming/issues/495)
* **messaging:** write due intents and contribution sets with SQL on the caller's transaction ([c900a2e](https://github.com/oxface/gloaming/commit/c900a2e00b618e9823e976a3a37749a89849dae5))
* name agent and conversation columns in snake_case ([cdde613](https://github.com/oxface/gloaming/commit/cdde613d8306906be63d4eb37d8fcbe33f05fa5c)), refs [#608](https://github.com/oxface/gloaming/issues/608)
* **persistence:** accept No Reset On Close for transaction-local row security ([48263b1](https://github.com/oxface/gloaming/commit/48263b1e99e2824e77eb920c752cce12f3d7c652))
* **persistence:** add tenantless RLS lanes with exempt-role policies (G5) ([#188](https://github.com/oxface/gloaming/issues/188)) ([48f2a50](https://github.com/oxface/gloaming/commit/48f2a50f56cdd128e2038a7735e2be6bc8a443aa))
* **persistence:** adopt same-tenant PostgreSQL transactions (G4) ([#186](https://github.com/oxface/gloaming/issues/186)) ([54296f6](https://github.com/oxface/gloaming/commit/54296f628200226e05bc66a9bf336afb22deaac5))
* **persistence:** apply tenant row security policies from the model ([40b0d5f](https://github.com/oxface/gloaming/commit/40b0d5f356db635812ae80134e1638847225731e))
* **persistence:** configure tenant ownership from a context parameter ([80a57c7](https://github.com/oxface/gloaming/commit/80a57c791f4b96257881e1ca0dd8670aa7bd3abc))
* **persistence:** give the tenant ownership filter a default name ([11eaadf](https://github.com/oxface/gloaming/commit/11eaadf111f8333740f3ebc0078db7d03b10b8a6))
* **persistence:** install row security with its registration ([6cfc2bf](https://github.com/oxface/gloaming/commit/6cfc2bfceb175bd6dd2ef9cf3cbf4bba1aa4ae0b))
* **persistence:** public tenant-ownership metadata for providers ([#235](https://github.com/oxface/gloaming/issues/235)) ([de594c3](https://github.com/oxface/gloaming/commit/de594c3f18bbbffb891486c76f722b7ebf9fdf66))
* **persistence:** read the operation tenant from the ownership filter's member ([721b940](https://github.com/oxface/gloaming/commit/721b9403351c07d4986004927645eec50dd7f71e))
* **persistence:** refuse a switched session in row security verification ([33b2a30](https://github.com/oxface/gloaming/commit/33b2a3028ee74db02d714fb77c660fc7d47adce8))
* **persistence:** return the row security policy script that ApplyAsync executes ([0aa0327](https://github.com/oxface/gloaming/commit/0aa032756d4173e6dd37e6ac6b30e155ab1dc972))
* **persistence:** scaffold RLS policies from the model in EF migrations (G2 scaffolding) ([a013581](https://github.com/oxface/gloaming/commit/a0135812937f9ce87618c51b718ff627d060fb30))
* **persistence:** verify row security through an NpgsqlDataSource ([64037ab](https://github.com/oxface/gloaming/commit/64037ab9d987d483cea67104e732bb5dcf5c51d4))
* **persistence:** verify row security with the one storage call ([7eea6b4](https://github.com/oxface/gloaming/commit/7eea6b42c245d2989b52a6e5dda07815f90cacff))
* **tenancy:** register the tenant context with AddTenantContext ([7e7417c](https://github.com/oxface/gloaming/commit/7e7417c9aad751fc590a695f60a9a41d244496dd))


### Bug Fixes

* **actor-identity:** refuse a repeated HTTP actor registration ([f8018e4](https://github.com/oxface/gloaming/commit/f8018e42ae285c8360d4824087e840d667cc233e)), refs [#528](https://github.com/oxface/gloaming/issues/528)
* **actoridentity:** keep the first actor when error handling re-executes in a fresh scope ([d50fc6c](https://github.com/oxface/gloaming/commit/d50fc6c222bf9065acb86e94b3b803a02f0754c8))
* admit only PostgreSQL-storable messages at intake ([#197](https://github.com/oxface/gloaming/issues/197)) ([e894dd0](https://github.com/oxface/gloaming/commit/e894dd05306d1418af54dbee184832d473bc4515))
* **agents:** apply one failure rule to every workflow turn ([12556f3](https://github.com/oxface/gloaming/commit/12556f3b0cfd23adeabbd8c2ba43e2743cae72ed))
* **agents:** bound each EF chat-history snapshot in bytes ([baec4b7](https://github.com/oxface/gloaming/commit/baec4b790526c3ba410f467c0f8ae350ab3f3bf8))
* **agents:** drop redundant Microsoft.Agents.AI package references ([08ffeb7](https://github.com/oxface/gloaming/commit/08ffeb7757e2e530dee5e701fbf488d46b11b793))
* **agents:** report a missing history snapshot as InvalidOperationException ([e6c4103](https://github.com/oxface/gloaming/commit/e6c4103b91d98d64f4a843fddabbfb87537d7b51))
* **agents:** report unreadable stored agent state as InvalidDataException ([407e290](https://github.com/oxface/gloaming/commit/407e29064ed21c6a09cd5136f91d69cbe577b7cd))
* **agents:** save only the store's own row in a history or checkpoint write ([dfde120](https://github.com/oxface/gloaming/commit/dfde1200875505f99fb355e988a076e7289cb64e))
* **agents:** throw the caller's cancellation from the agent and transcript stores ([581c998](https://github.com/oxface/gloaming/commit/581c998a52b85a6396f670578b433518ef38a3ab))
* align PostgreSQL identifier diagnostics by grammar ([722d2c2](https://github.com/oxface/gloaming/commit/722d2c2fd35df848ded082851cc955952b390f68))
* **auditing:** accept a stored time within one microsecond on every database ([d3524d3](https://github.com/oxface/gloaming/commit/d3524d34682da9d404c6ebbef9f197f8a005827c))
* **auditing:** admit audit details within the JSON admission limits ([89d5d13](https://github.com/oxface/gloaming/commit/89d5d131fcd9016409c3227856c450922e250e3c))
* **auditing:** admit audit envelope text with TextAdmission ([32dcc1c](https://github.com/oxface/gloaming/commit/32dcc1c0c69a8c6a7b89bdf3378b85a704e5d36a))
* **command-receipts,messaging:** declare no database driver the package does not use ([902d476](https://github.com/oxface/gloaming/commit/902d4768dc87f78a93e90f945003ecf6bc70ea51))
* **command-receipts:** keep the payload out of the text of a receipt's result ([ef35a3b](https://github.com/oxface/gloaming/commit/ef35a3b3fd31dd1ff619bf2e90a5e5dafcff93bb)), refs [#403](https://github.com/oxface/gloaming/issues/403)
* **command-receipts:** move receipt guards onto the staged-participation API ([788993f](https://github.com/oxface/gloaming/commit/788993f821c9d9a5f4dddbf63a5619149a01e171))
* **command-receipts:** name the rejected key parameter ([33afca4](https://github.com/oxface/gloaming/commit/33afca4bbab5bb01bda5e9398d5f5fb7e720d06f))
* **command-receipts:** refuse an ambient transaction ([d7a2f36](https://github.com/oxface/gloaming/commit/d7a2f36d2943ac0ae25b271a41c14dab7e052630))
* **command-receipts:** refuse an operation ID in another form in the SQLite table ([985a72b](https://github.com/oxface/gloaming/commit/985a72b1d0dfa5913bb235f4918a586306dc758e))
* **command-receipts:** throw the caller's cancellation from every receipt operation ([c312b49](https://github.com/oxface/gloaming/commit/c312b493e96dcae734ce8aae85ade34c95d5bcd2))
* **conversations:** refuse a payload over its budget with JsonException ([7f18ee6](https://github.com/oxface/gloaming/commit/7f18ee66f193579f5e554599dca52933d1b8ff84))
* **conversations:** save only the entry in a transcript append ([dfde120](https://github.com/oxface/gloaming/commit/dfde1200875505f99fb355e988a076e7289cb64e))
* **conversations:** store transcript occurrence times in UTC ([2437da4](https://github.com/oxface/gloaming/commit/2437da4a909218404dd0714551ba4944522c8318))
* **deps:** take .NET 10.0.16 servicing for GHSA-jhxf-6qff-p2jg ([34580fd](https://github.com/oxface/gloaming/commit/34580fd803343ff82a92872fab589e3148f85def))
* **deps:** take RabbitMQ.Client 7.3.1 ([fe3122a](https://github.com/oxface/gloaming/commit/fe3122a9a75b55cd2513c56c2292b31e1b0b863c))
* **efcore:** keep each context's operation apart in a shared save coordinator ([a04a325](https://github.com/oxface/gloaming/commit/a04a325dfb136218e4c835295acb26a2a2d93498))
* **efcore:** leave change detection to the consumer when automatic detection is off ([08bb6da](https://github.com/oxface/gloaming/commit/08bb6da23b088362d418439079c53986199100ab))
* **efcore:** name the context type when the save coordinator is installed for another one ([cac1e62](https://github.com/oxface/gloaming/commit/cac1e62e7619664c453c21e0b2d569f4a6bf3ded))
* **efcore:** refuse a read on a transaction that ended underneath EF ([33903c9](https://github.com/oxface/gloaming/commit/33903c94af6c08e7f3ba0f3264cc9b4d888d8a7a))
* **efcore:** refuse a second partition selector or capability lifetime ([908f0e6](https://github.com/oxface/gloaming/commit/908f0e6ab27b23f71282bf904d736bc426bfe240)), refs [#528](https://github.com/oxface/gloaming/issues/528)
* **efcore:** reject natively ended transactions in staged participation ([#250](https://github.com/oxface/gloaming/issues/250)) ([a8e1f6a](https://github.com/oxface/gloaming/commit/a8e1f6acfb6621fe2a9a759fc72b84cb80654922))
* **efcore:** share one check for the open transaction ([c7fdc12](https://github.com/oxface/gloaming/commit/c7fdc12f3e9eb54c1c8f577c3519ad63c45c152b))
* **efcore:** share one translation of a caller's cancellation ([64bf8c0](https://github.com/oxface/gloaming/commit/64bf8c002a9af4541b37643b024a22023ae9169f))
* **event-sourcing:** report faults of a consumer's mapping and reader with their own types ([0d096ee](https://github.com/oxface/gloaming/commit/0d096eebb52d9ad9fc9bf8146e7665cfe04faae2))
* **eventreactions:** refuse a save whose reactions run on another context instance ([34b281e](https://github.com/oxface/gloaming/commit/34b281e2ae1316342306f1f964f5997662fe80f9))
* **events:** classify accessor failures in an upcaster as an invalid payload ([b8b4e70](https://github.com/oxface/gloaming/commit/b8b4e70c039fcc957e434525151e9c4a15f28cbb))
* **events:** keep the payload out of the text of a serialized event ([3203922](https://github.com/oxface/gloaming/commit/3203922aff2ff29d4b0fb634ce257f00790c8f29)), refs [#403](https://github.com/oxface/gloaming/issues/403)
* **eventsourcing:** admit inserted event payloads in the save guard ([a0c60a7](https://github.com/oxface/gloaming/commit/a0c60a71ba0ae29ad44aa812bad32db9e3409de4))
* **eventsourcing:** clamp a trailing writer clock instead of failing the append ([b8b4e70](https://github.com/oxface/gloaming/commit/b8b4e70c039fcc957e434525151e9c4a15f28cbb))
* **eventsourcing:** count feed page bytes in UTF-8 on every server encoding ([1a408fd](https://github.com/oxface/gloaming/commit/1a408fd99e27607d33325d9b877f2fba0ff31d15))
* **eventsourcing:** finish a turn or regeneration whose commit has begun ([150f354](https://github.com/oxface/gloaming/commit/150f354463f1d576afc9c95d0c9559880c94a353))
* **eventsourcing:** keep events out of the text of feed and replay records ([6dff7fc](https://github.com/oxface/gloaming/commit/6dff7fc935c67cd3c78d31d576d3904be7a5d7f7)), refs [#403](https://github.com/oxface/gloaming/issues/403)
* **eventsourcing:** keep SQLite feed capture atomic under every conflict policy ([c28a44e](https://github.com/oxface/gloaming/commit/c28a44e3565298e84fbd9396e95ae488d402f1c8))
* **eventsourcing:** leave the checkpoint row untouched on idle projection turns ([032c6e5](https://github.com/oxface/gloaming/commit/032c6e5bcf928c0237e58de49d8da5df8394eff6))
* **eventsourcing:** let a feed page be as large as the reader allows ([d31e011](https://github.com/oxface/gloaming/commit/d31e011124484ded6335f421744a82ae9e117103))
* **eventsourcing:** name the stream and event check constraints after their tables ([e9ed290](https://github.com/oxface/gloaming/commit/e9ed29084f5ebfa81cddca9119741bf8e8548376))
* **eventsourcing:** refuse a feed reducer that replaces the transaction ([0316c73](https://github.com/oxface/gloaming/commit/0316c73cf23d5e5c2048ffb323397451518e3a62))
* **eventsourcing:** refuse a repeated store or rebuilder registration ([fcf42ef](https://github.com/oxface/gloaming/commit/fcf42ef0751936d105954d27b5566c5164d739a6)), refs [#528](https://github.com/oxface/gloaming/issues/528)
* **eventsourcing:** refuse a second, different storage configuration ([e6b89d3](https://github.com/oxface/gloaming/commit/e6b89d3ee42f035811738155c8956377a91b0912))
* **eventsourcing:** refuse SQLite feed timestamps that roll over ([02e08ed](https://github.com/oxface/gloaming/commit/02e08eda3b5e7ea3671b3116a4e1721f0fb6c4bb))
* **eventsourcing:** regenerate only on a context whose connection is closed ([e727f7a](https://github.com/oxface/gloaming/commit/e727f7a55fc07aaeaf1cbb197fd86e5043209d7e))
* **eventsourcing:** reject natively ended transactions in the feed callback guard ([5faff9a](https://github.com/oxface/gloaming/commit/5faff9a17c6d725f22100ba4fefaebbbd32d2858))
* **eventsourcing:** replace the first storage options on a second call ([b233577](https://github.com/oxface/gloaming/commit/b23357760aff3ce508e089083b1e464024adcf9a))
* **eventsourcing:** report an unreadable checkpoint or event as InvalidDataException ([584caff](https://github.com/oxface/gloaming/commit/584caff0f8e52fdc01922fd3fd54ab322b5c99e7))
* **eventsourcing:** report an unreadable SQLite feed identity as InvalidDataException ([a98e4bc](https://github.com/oxface/gloaming/commit/a98e4bc08f7bf1c90fd9903addd0018280ac466b))
* **eventsourcing:** restore spaces in feed diagnostics ([264e390](https://github.com/oxface/gloaming/commit/264e39007fd418c5689d2b9432307a9be59b2c27))
* **eventsourcing:** support SQL Server with READ_COMMITTED_SNAPSHOT off ([783623c](https://github.com/oxface/gloaming/commit/783623cd20cb711d8691a09ddf0f7ee96c4200a0))
* **eventsourcing:** throw cancellation requested before an uncommitted outcome ([814897f](https://github.com/oxface/gloaming/commit/814897f52a1aa3c6a4e9f05e2f4d9902d5520470))
* **eventsourcing:** throw the caller's cancellation from loads, reads and rebuilds ([fa4f97f](https://github.com/oxface/gloaming/commit/fa4f97fa884fa327da8d54f4ba76f2d60cf84cf7))
* **eventsourcing:** throw the caller's cancellation from owned transactions ([ca101a2](https://github.com/oxface/gloaming/commit/ca101a249513fa5bbb9392662729ef5b6918843a))
* **eventsourcing:** verify projection output as its columns store it, in one read ([303e29e](https://github.com/oxface/gloaming/commit/303e29e4850db2732731dc4c23d999d626954622))
* **json:** admit every payload through one JsonAdmission rule ([#217](https://github.com/oxface/gloaming/issues/217)) ([6f7e8df](https://github.com/oxface/gloaming/commit/6f7e8dfb4b1517ca709a43b2ed7f6330bb4d9384))
* **json:** measure the JSON size budget in UTF-8 bytes and let each store set it ([57a6a3e](https://github.com/oxface/gloaming/commit/57a6a3e951b17df3ce2186e4bbdeb0f44565b67b))
* **json:** reject invalid UTF-8 in admitted JSON as JsonException ([ea0e741](https://github.com/oxface/gloaming/commit/ea0e741fda26b7c24953628b96a912c1feab528a))
* **messaging:** apply one key, payload and identity rule on every database ([7de4552](https://github.com/oxface/gloaming/commit/7de4552a94f14b7c8af7c5e399720124c1d83506))
* **messaging:** begin the EF inbox transaction only on a closed connection ([63027ac](https://github.com/oxface/gloaming/commit/63027ac17684e78f7ba09fad0557012d5f774db9))
* **messaging:** bound envelope identity text to 256 UTF-16 code units ([a1b6204](https://github.com/oxface/gloaming/commit/a1b6204fc0baa55ce28275f8fdac431a0cb2e9a4))
* **messaging:** bound outbox publication by its lease ([f93a070](https://github.com/oxface/gloaming/commit/f93a07032508e56a307a0cc06d379c20e6209b09))
* **messaging:** close a contribution set whose timeout signal row is gone ([381ad0d](https://github.com/oxface/gloaming/commit/381ad0dc56aa76669fe0917b67dea05f50c3ea5a))
* **messaging:** count SQL Server changed rows with @@ROWCOUNT ([5782924](https://github.com/oxface/gloaming/commit/57829242f10ed110bf6536308ecb1fee2148cfe6))
* **messaging:** define disposal of unreadable contribution and recurrence rows ([#226](https://github.com/oxface/gloaming/issues/226)) ([b7a6f6c](https://github.com/oxface/gloaming/commit/b7a6f6c8d8bcd60e6bf7c0923e43a58d2fda0826))
* **messaging:** fail an inbox step on SQL Server whose handler ended its transaction ([1890e38](https://github.com/oxface/gloaming/commit/1890e38d0df6fd6ccf3d9c8c55f13c6bc16a18d3))
* **messaging:** fail an inbox step whose handler replaced its transaction ([0f27e8a](https://github.com/oxface/gloaming/commit/0f27e8a75955bd5db5d0eb7aae3096924014072a))
* **messaging:** fence outbox completion and accounting on the lease token only ([50ccd19](https://github.com/oxface/gloaming/commit/50ccd19e635496b884316b5ed82c671811028d2e))
* **messaging:** find a workflow only by its exact type and tenant ([275009f](https://github.com/oxface/gloaming/commit/275009f4ad00c9c30369a73306f46e18cc9ded33))
* **messaging:** finish completion and failure accounting despite cancellation ([c1a2273](https://github.com/oxface/gloaming/commit/c1a227365b54f7ee32f98a1fbe8e663c7d8b4a9a))
* **messaging:** hand PostgreSQL payloads on without the whitespace JSONB renders ([751b20b](https://github.com/oxface/gloaming/commit/751b20bb5c75ee3d529bf1be908cf8dd73624721))
* **messaging:** hash only the rules of a recurrence zone ([b1c3da9](https://github.com/oxface/gloaming/commit/b1c3da9d71fed22551bbc88e6dd563aa0cf019d7))
* **messaging:** hold each provided Messaging table to its Configure mapping ([#232](https://github.com/oxface/gloaming/issues/232)) ([c2b3e20](https://github.com/oxface/gloaming/commit/c2b3e20744f3e527cf7702438225431317453434))
* **messaging:** hold the workflow table to the provided-table mapping check ([9385e41](https://github.com/oxface/gloaming/commit/9385e41570c1f5f4672a38b968bf320254bd94d5))
* **messaging:** keep a dispatcher's route selection as it was registered ([57d1826](https://github.com/oxface/gloaming/commit/57d1826c5449e04e01472d0fc3bead46c82da181)), refs [#390](https://github.com/oxface/gloaming/issues/390)
* **messaging:** keep a worker polling after an unconfirmed fault ([68afcdb](https://github.com/oxface/gloaming/commit/68afcdb0f770f6fa55b72486c9d330206db1fd9f))
* **messaging:** keep payloads out of the text of retained records ([0e257cb](https://github.com/oxface/gloaming/commit/0e257cb8a1893bbff5404e7ca17dd70eaae2e845)), refs [#403](https://github.com/oxface/gloaming/issues/403)
* **messaging:** keep stored values out of worker logs and log each failure once ([ec3e970](https://github.com/oxface/gloaming/commit/ec3e970c249716b38bc2c429822bcb567b5962dd)), refs [#627](https://github.com/oxface/gloaming/issues/627)
* **messaging:** keep the runtime version out of recurrence generations ([ecd7bab](https://github.com/oxface/gloaming/commit/ecd7babd4dc9abc458b6564216ba1b95ae69e303))
* **messaging:** keep the SQL Server claim to one row for any route selection ([59e2e62](https://github.com/oxface/gloaming/commit/59e2e6263f6f74311cefe503605c2880417c1523))
* **messaging:** lock only the claimed row in the SQL Server outbox ([bbc6dec](https://github.com/oxface/gloaming/commit/bbc6decfa0a971ed169bcb90a5b0c079a735cbc5))
* **messaging:** lock only the processed delivery in the SQL Server inbox ([33b6f99](https://github.com/oxface/gloaming/commit/33b6f990ec32cfc32974677014181404178008c2))
* **messaging:** map workflow input and state as JSON text on every provider ([7cd4800](https://github.com/oxface/gloaming/commit/7cd48004cab4a7005fc2fe7183d61c44dab3ed3d))
* **messaging:** plan an earlier recurrence observation at the retained one ([23cd018](https://github.com/oxface/gloaming/commit/23cd018e77cd690c2465359c253b758ff0891254))
* **messaging:** recover unreadable retained envelopes ([ba815ce](https://github.com/oxface/gloaming/commit/ba815ce38ed179df28696301efbd7f0813da517c))
* **messaging:** refuse a PostgreSQL workflow turn whose method replaced the transaction ([8026ba3](https://github.com/oxface/gloaming/commit/8026ba381f6ec3570c914057eed0cc4e0717e93b)), refs [#581](https://github.com/oxface/gloaming/issues/581)
* **messaging:** refuse a recurrence calendar answer that does not advance ([e5333bb](https://github.com/oxface/gloaming/commit/e5333bb5efd9c74c199bc1f20f7948b0174b6a20))
* **messaging:** refuse a repeated registration and name its store ([5aab1d2](https://github.com/oxface/gloaming/commit/5aab1d2292d36588e9142e7e07ee6adb02e68dc2)), refs [#390](https://github.com/oxface/gloaming/issues/390)
* **messaging:** refuse a reply that is not valid with InvalidDataException ([b198c77](https://github.com/oxface/gloaming/commit/b198c77ddfe04fda05e97a21feb5915763690175))
* **messaging:** refuse a subscription key at registration that no store admits ([594b19c](https://github.com/oxface/gloaming/commit/594b19c9b17db796475906add87200532c639468)), refs [#390](https://github.com/oxface/gloaming/issues/390)
* **messaging:** refuse an identifier in another form in the SQLite tables ([20676f2](https://github.com/oxface/gloaming/commit/20676f259d2cbd85bd11458a17ab10ecd09c1009)), refs [#651](https://github.com/oxface/gloaming/issues/651)
* **messaging:** refuse SQL Server dispatch inside a transaction begun as SQL text ([2adeb9a](https://github.com/oxface/gloaming/commit/2adeb9a00ccd849c19cf90581d1539e21987fd84))
* **messaging:** refuse SQL Server keys longer than the tables hold before any SQL ([fd59a13](https://github.com/oxface/gloaming/commit/fd59a136cda4a319205c19625427b3ccb29f5d4b))
* **messaging:** reject a replacement workflow ledger converter ([9385e41](https://github.com/oxface/gloaming/commit/9385e41570c1f5f4672a38b968bf320254bd94d5))
* **messaging:** reject a second dispatcher or processor for one context ([007005a](https://github.com/oxface/gloaming/commit/007005a6bdaf7dda039df47f015c7d11452c4c42))
* **messaging:** reject braces in due-intent and contribution table names ([bf81614](https://github.com/oxface/gloaming/commit/bf816145ab7c67ad6ee38b83ba235d01f035a577))
* **messaging:** reject query filters on due-intent occurrences ([1f40cf9](https://github.com/oxface/gloaming/commit/1f40cf92374fed8349c0b586de0a83389eeaee4c))
* **messaging:** relay retained payloads without the whitespace PostgreSQL renders ([6f2297f](https://github.com/oxface/gloaming/commit/6f2297ff64890a6b675e32d374ba48fe38c385f3))
* **messaging:** report a missing workflow as InvalidOperationException ([8c624fc](https://github.com/oxface/gloaming/commit/8c624fc4bba1a8e203f84446706507c686348de0))
* **messaging:** report an unreadable SQLite identifier as InvalidDataException ([daa64fd](https://github.com/oxface/gloaming/commit/daa64fd0e9e0e77c894a8e132d2f2d5f7cb9aad8))
* **messaging:** report an unreadable workflow row as InvalidDataException ([b98846e](https://github.com/oxface/gloaming/commit/b98846e663e25c3dc0bcd9ac286f1b0f8df89901))
* **messaging:** retry a worker's attempt whose scope fails to resolve or dispose ([78dfc6e](https://github.com/oxface/gloaming/commit/78dfc6ebb0ac59767183b1faee53075fb6bdfe9c))
* **messaging:** roll back an inbox attempt whose handler returns after cancellation ([1628cd2](https://github.com/oxface/gloaming/commit/1628cd219e498e43560e1313bcf906a31124715e))
* **messaging:** save no tracked change after an EF inbox handler ended its transaction ([e63ea7a](https://github.com/oxface/gloaming/commit/e63ea7a46f7bccbe10fc4e7e29994a28ecf401a1))
* **messaging:** scope inbox dead-letter cursors to their table ([64d864d](https://github.com/oxface/gloaming/commit/64d864d47426df318e2b32186f4a867bd8e66364))
* **messaging:** seek one delivery in the SQL Server inbox step ([8937c45](https://github.com/oxface/gloaming/commit/8937c4538a905ef2a9c24d72e5a04857eb613e11))
* **messaging:** store every admitted JSON payload in the SQL Server tables ([3ce29fe](https://github.com/oxface/gloaming/commit/3ce29fec53481bbd7d0bc0c7b590c596996c6dc7))
* **messaging:** throw the caller's cancellation from the EF connection and transaction sources ([63b17ff](https://github.com/oxface/gloaming/commit/63b17ff8df0ab33c1690c839b5efbd1056f6f0ba))
* **messaging:** track locked contribution and recurrence generations under a no-tracking default ([12d6381](https://github.com/oxface/gloaming/commit/12d6381d9dfa09a092f20269d09150ccb803d286))
* **messaging:** track locked due-intent occurrences under a no-tracking default ([bf81614](https://github.com/oxface/gloaming/commit/bf816145ab7c67ad6ee38b83ba235d01f035a577))
* **messaging:** treat a statement the caller cancelled as a cancellation ([fc770c2](https://github.com/oxface/gloaming/commit/fc770c237f04deb20132767d1024a5e0cc2e47ea))
* **messaging:** write nothing after consumer code ends a step's transaction ([2f3b076](https://github.com/oxface/gloaming/commit/2f3b07679e2e799f368da63c015aa711ce74e201)), refs [#414](https://github.com/oxface/gloaming/issues/414)
* name the parameter and the one cause of argument errors ([6764a72](https://github.com/oxface/gloaming/commit/6764a720672d5e270b24b4342198fd62aea38709))
* **packages:** describe each package by its capability ([4705635](https://github.com/oxface/gloaming/commit/47056357fd855f1b4cec0f95e875a8a72b61d731))
* **persistence:** compare the RLS adoption check under pg_catalog's C collation ([8016385](https://github.com/oxface/gloaming/commit/8016385a7cca60a10805363e8a24606734d77c9c))
* **persistence:** name the ownership context member without an assembly version ([3c1b12a](https://github.com/oxface/gloaming/commit/3c1b12ab097de04ca7ad59f706163f920ac03d5d))
* **persistence:** qualify the comparison operators in RLS setup and adoption ([fc0fadd](https://github.com/oxface/gloaming/commit/fc0fadd83aed631aede415257267cbb4702e7673))
* **persistence:** refuse a repeated row security registration ([f4c6cc2](https://github.com/oxface/gloaming/commit/f4c6cc2f1ae2288c1c54d3e129644eee0b9a127a)), refs [#528](https://github.com/oxface/gloaming/issues/528)
* **persistence:** refuse a row security name longer than 63 UTF-8 bytes ([ad0ab03](https://github.com/oxface/gloaming/commit/ad0ab030da0fd03bd7183bde1fd46f08f3ef2e62))
* **persistence:** refuse a tenant-owned query from an unrelated context type ([6bdda9d](https://github.com/oxface/gloaming/commit/6bdda9d3c75d4c1986386627bb7578f2342ca168))
* **persistence:** refuse an ambient transaction when deploying row security ([04232d3](https://github.com/oxface/gloaming/commit/04232d351802bdec986815ad9fb16a2b583bf8b7))
* **persistence:** refuse ending an RLS transaction from another operation scope ([e4436b2](https://github.com/oxface/gloaming/commit/e4436b2523377c0aa258d2b7709abad3df200b00))
* **persistence:** refuse ending another context's RLS transaction ([265804f](https://github.com/oxface/gloaming/commit/265804f96eccfecf5dbd4817b1ff6b49e2a4c461))
* **persistence:** reject partitioned and inheritance tables in the RLS verifier ([28c5e40](https://github.com/oxface/gloaming/commit/28c5e40dac740206d576c4536df7c521540d3c95))
* **persistence:** reject TRUNCATE, REFERENCES and TRIGGER in the RLS verifier ([9ca2553](https://github.com/oxface/gloaming/commit/9ca2553ba2ea2084d207bc2e89f5d1fbc6066012))
* **persistence:** report an unconfirmed commit of a row security deployment ([c607e68](https://github.com/oxface/gloaming/commit/c607e68b0fc6f06ff34b738839a113c95cda1c4f))
* **reactions:** refuse events no save would dispatch and repeated reactions ([a04a325](https://github.com/oxface/gloaming/commit/a04a325dfb136218e4c835295acb26a2a2d93498))
* refuse a missing or wrong transaction in one wording ([9088702](https://github.com/oxface/gloaming/commit/908870218860b3e0840f4a404321c3d7dda6b506))
* remove undocumented public types and correct two guard failures ([b2a2f34](https://github.com/oxface/gloaming/commit/b2a2f34d7fd949328be46445dd86c9e679f1e289))
* report blank identifiers using the grammar diagnostic ([6b2329f](https://github.com/oxface/gloaming/commit/6b2329f6c4a0b97e3ba1fdbf2e31133f3312485c))
* **storage-verification:** refuse a blank expected table script on PostgreSQL ([7263a76](https://github.com/oxface/gloaming/commit/7263a766ca4d0efac7cc10ac94875c256f9a8f87))
* **storage-verification:** throw the caller's cancellation from a table verification ([3b1ef0d](https://github.com/oxface/gloaming/commit/3b1ef0d7cecf5e41eed1540675e1637cf9d7553b))
* **tenancy:** accept an internationalized subdomain ([#473](https://github.com/oxface/gloaming/issues/473)) ([9ae2a70](https://github.com/oxface/gloaming/commit/9ae2a7032290ddb19b7d1280e1b137e87f44864f))
* **tenancy:** keep the first tenant context when error handling re-executes ([fd7c7b9](https://github.com/oxface/gloaming/commit/fd7c7b9567fbc495b9501a0326ee167525e0965b))
* **tenancy:** keep the first tenant when a fresh error scope is re-executed twice ([b3d6810](https://github.com/oxface/gloaming/commit/b3d681033c054bbc0fc2a5a0748201fa7e681cd7))
* **tenancy:** recognize every short-circuit endpoint by its interface ([71928e3](https://github.com/oxface/gloaming/commit/71928e3080ac96e4cd615c16fa6a09e77bef0fa5))
* **tenancy:** refuse a repeated HTTP tenancy registration ([60392fc](https://github.com/oxface/gloaming/commit/60392fc84949d0123555edecdef71e53d5ed9f77)), refs [#528](https://github.com/oxface/gloaming/issues/528)
* **tenancy:** refuse an ended transaction by name when applying row security ([9b2b1e1](https://github.com/oxface/gloaming/commit/9b2b1e1fa328fd4531cd35741ef3892d9d58ffa6))
* **tenancy:** return the options from UseTenantSubdomainHosts ([4306c91](https://github.com/oxface/gloaming/commit/4306c91aac2442d329bf2482ae544ffc058bcf50)), refs [#630](https://github.com/oxface/gloaming/issues/630)
* **tenancy:** return the subdomain candidate in lower case ([0ec94ed](https://github.com/oxface/gloaming/commit/0ec94ed6fe1798139365c7f0fe2d908914251101))
* **workflows:** honor checkpoint-free turn shutdown ([12e8551](https://github.com/oxface/gloaming/commit/12e855137aea29488b7bbdd31a084ca072e14c32))
* **workflows:** preserve execution failure during cleanup ([b3e7ed8](https://github.com/oxface/gloaming/commit/b3e7ed8dd28b500443feafe430da3c879dfbd80c))
* **workflows:** share the native drain with evaluations ([839e917](https://github.com/oxface/gloaming/commit/839e91737b769c2281c6faf7e2a9aa1d9d5ff207))


### Performance Improvements

* **agents:** read no parent payload when creating a checkpoint ([2fd9aff](https://github.com/oxface/gloaming/commit/2fd9aff7c61865793d2bd92afb014509667b2bc0))
* **aspnetcore:** construct HTTP context resolvers only when establishment runs ([a165c02](https://github.com/oxface/gloaming/commit/a165c0277240b4d1cbbd3f2816110d485a69357b))
* **command-receipts:** declare SQL Server text parameters as nvarchar(4000) or nvarchar(max) ([b79ba79](https://github.com/oxface/gloaming/commit/b79ba79fe585f6dd07257a6ea540a9ccebf566aa))
* **eventsourcing:** scan the tracker once per guarded save and use time-ordered event ids ([b8b4e70](https://github.com/oxface/gloaming/commit/b8b4e70c039fcc957e434525151e9c4a15f28cbb))
* **eventsourcing:** seek feed reads to the cursor's position ([aea291c](https://github.com/oxface/gloaming/commit/aea291cf84500e333ec88b4e08e9b64c888eaf03))
* **json:** admit a JSON value with one copy of its text ([2aac521](https://github.com/oxface/gloaming/commit/2aac521894fb567f9c0f60becf382610baf596d8))
* **messaging:** bound outbox claims and inbox selection by the statement clock ([a4e8c13](https://github.com/oxface/gloaming/commit/a4e8c139bf610324c1f3834a1b001c7d8a79f390))
* **messaging:** declare SQL Server text parameters as nvarchar(4000) or nvarchar(max) ([7f5dc42](https://github.com/oxface/gloaming/commit/7f5dc42ba0b9cc7e40867df559c9b7bab88936c0))


### Code Refactoring

* **actoridentity:** remove AddHttpActorContext's inner-evaluator factory overload ([262d45c](https://github.com/oxface/gloaming/commit/262d45c3c3e4fa1da34d01f88b8229c1e20be28b))
* **efcore:** drop the save coordinator's blanket failure latch ([d0d44c4](https://github.com/oxface/gloaming/commit/d0d44c4c014d12ea3bc1388a75135b0ee82ac1b0))
* **efcore:** name save capabilities as the glossary does ([575a386](https://github.com/oxface/gloaming/commit/575a386f941937e45bef6ba193ac86d93a1999b9))
* **efcore:** name the save coordinator's installation after it ([1c14524](https://github.com/oxface/gloaming/commit/1c14524fa741ac4df9fe1d0630d114aba4f1c0c1))
* **efcore:** name the save guards' registrations after them ([cc12902](https://github.com/oxface/gloaming/commit/cc129023cafc68b2eb515dc83d7e720ca66a1ee1))
* **efcore:** run every save capability through the save coordinator only ([#302](https://github.com/oxface/gloaming/issues/302)) ([a04a325](https://github.com/oxface/gloaming/commit/a04a325dfb136218e4c835295acb26a2a2d93498))
* **evaluations:** pass the failure observer to RunAsync as an interface ([c99190c](https://github.com/oxface/gloaming/commit/c99190c842e72c310a7105bde49d89c07e54a25f))
* **evaluations:** take targets and checks as named interfaces ([74c7f45](https://github.com/oxface/gloaming/commit/74c7f45cea4fe47ce7c382d177360d24409145a8))
* **event-reactions:** select extra event buffers through IPendingEventSource ([14d0148](https://github.com/oxface/gloaming/commit/14d0148fc6bf80588a86f8b937edb88d65434483))
* **event-sourcing:** take a projection's reducer as IProjection&lt;TContext&gt; ([3f017a9](https://github.com/oxface/gloaming/commit/3f017a912576425f68a7481b4858548156681373))
* **eventsourcing:** check the turn's transaction once, with EF alone ([a0da380](https://github.com/oxface/gloaming/commit/a0da3805167d8d384e9102eb9b2e26e69c1c3737))
* **eventsourcing:** contracts into the core, one-statement read, clock clamp, conflict classifier, rebuild saves ([#269](https://github.com/oxface/gloaming/issues/269)) ([b8b4e70](https://github.com/oxface/gloaming/commit/b8b4e70c039fcc957e434525151e9c4a15f28cbb))
* **eventsourcing:** delete the guards against the consumer's own EF code ([#350](https://github.com/oxface/gloaming/issues/350)) ([0a4da70](https://github.com/oxface/gloaming/commit/0a4da707e28257d9b6e504fcffa002cc2ba78530))
* **eventsourcing:** drop regeneration progress and the combined registration ([b8b4e70](https://github.com/oxface/gloaming/commit/b8b4e70c039fcc957e434525151e9c4a15f28cbb))
* **eventsourcing:** drop the unused inline-state stream identity ([66fb1eb](https://github.com/oxface/gloaming/commit/66fb1eba698b21fd846fd2b130900472b5ec969f))
* **eventsourcing:** make the inline state store its own base class ([dc0f845](https://github.com/oxface/gloaming/commit/dc0f845427c7645519e4988573ceec8e0593087f)), refs [#553](https://github.com/oxface/gloaming/issues/553)
* **eventsourcing:** read the stream header and inline state in one statement ([b8b4e70](https://github.com/oxface/gloaming/commit/b8b4e70c039fcc957e434525151e9c4a15f28cbb))
* **eventsourcing:** run the feed's own commands on the driver's timeout ([1b8798d](https://github.com/oxface/gloaming/commit/1b8798df0e4f93fa50a7d1c0a643a527deb3b0fb))
* **eventsourcing:** the rebuild saves its own repair in the caller's transaction ([b8b4e70](https://github.com/oxface/gloaming/commit/b8b4e70c039fcc957e434525151e9c4a15f28cbb))
* **eventsourcing:** validate captured history prefixes in one place ([#211](https://github.com/oxface/gloaming/issues/211)) ([a124210](https://github.com/oxface/gloaming/commit/a1242103df6f48a828d576d12dd3f2b4e3aa6df9))
* **messaging:** abbreviate Maximum to Max in public names ([69f6035](https://github.com/oxface/gloaming/commit/69f60357cc0e270acbcdd4c5b4d926e94c1f7536))
* **messaging:** call an operator's request a redrive ([43809a3](https://github.com/oxface/gloaming/commit/43809a36a876ee6c55567b2750d7e14a23952a2a))
* **messaging:** delete the workflow save guard ([e00f401](https://github.com/oxface/gloaming/commit/e00f401069e116ae0cdc06d138eb527fe4e4c02b))
* **messaging:** drop Gloaming.EntityFrameworkCore from the workflow package ([e00f401](https://github.com/oxface/gloaming/commit/e00f401069e116ae0cdc06d138eb527fe4e4c02b))
* **messaging:** drop Gloaming.Messaging.EntityFrameworkCore from the workflow package ([81cb116](https://github.com/oxface/gloaming/commit/81cb11606419a5107c02cf6486079febc142ebf2))
* **messaging:** drop the guards that repeat a check or refuse the caller's own argument ([a6b94ba](https://github.com/oxface/gloaming/commit/a6b94ba1376e753bec6a1e924e62f6a267a8aac3))
* **messaging:** finish the workflow package's setup clean-up ([81cb116](https://github.com/oxface/gloaming/commit/81cb11606419a5107c02cf6486079febc142ebf2))
* **messaging:** give dispatch and polling options init members with defaults ([f2f1b3b](https://github.com/oxface/gloaming/commit/f2f1b3b1c38e2396d3094634766f6f5c525722dc)), refs [#403](https://github.com/oxface/gloaming/issues/403)
* **messaging:** give each inbox store one failure policy, as the outbox has ([997a8ed](https://github.com/oxface/gloaming/commit/997a8edbfc313dc9aa019538810cfab795389fdd))
* **messaging:** map the due-intent payload as jsonb text ([bf81614](https://github.com/oxface/gloaming/commit/bf816145ab7c67ad6ee38b83ba235d01f035a577))
* **messaging:** move PostgreSQL inbox and outbox storage off EF ([#320](https://github.com/oxface/gloaming/issues/320)) ([b20655d](https://github.com/oxface/gloaming/commit/b20655da9a3d74f3b167c1cd5b5c799ec2d66efa))
* **messaging:** move storage-neutral contracts into Gloaming.Messaging; Hosting without EF ([#318](https://github.com/oxface/gloaming/issues/318)) ([326e145](https://github.com/oxface/gloaming/commit/326e1452ea70a09d0b4d2dc82ba89660bc3048ea))
* **messaging:** move the workflow types to the Gloaming.Messaging namespace ([3ce7c66](https://github.com/oxface/gloaming/commit/3ce7c664aaac31fcb6fdd2d086cddf54036590de)), refs [#495](https://github.com/oxface/gloaming/issues/495)
* **messaging:** name the inbox and outbox columns dead_lettered_at and tenant_key ([2ba675d](https://github.com/oxface/gloaming/commit/2ba675d6958e3a73eb98d210164345ff5df0444d))
* **messaging:** one WorkerPollingOptions record for both workers ([b4c087f](https://github.com/oxface/gloaming/commit/b4c087f322fdb227791a6af3acde78885ec91b64))
* **messaging:** page dead letters through DeadLetterPosition and DeadLetterPage ([479619b](https://github.com/oxface/gloaming/commit/479619be0885db75cdb84fe99125e51c62cad8ed))
* **messaging:** pass the inbox retry delay as a parameter ([5d947be](https://github.com/oxface/gloaming/commit/5d947be21543910bbf8c62fef89375832b46eede)), refs [#403](https://github.com/oxface/gloaming/issues/403)
* **messaging:** register a built workflow definition ([#281](https://github.com/oxface/gloaming/issues/281)) ([9385e41](https://github.com/oxface/gloaming/commit/9385e41570c1f5f4672a38b968bf320254bd94d5))
* **messaging:** remove the EF workflow package ([d75efa8](https://github.com/oxface/gloaming/commit/d75efa85db24758520e873f20def87e5000c2854)), refs [#495](https://github.com/oxface/gloaming/issues/495)
* **messaging:** resolve the workers' connections and transactions from sources ([e0ba686](https://github.com/oxface/gloaming/commit/e0ba686963d29f529cb3d563a32b63d24d8b4c24))
* **messaging:** share the dead-letter and failure decision types of outbox and inbox ([dc60afd](https://github.com/oxface/gloaming/commit/dc60afd1908cfab8d6d5274af29be28e0072ee55))
* **messaging:** store a recurrence's catch-up limit as CatchUpMax ([608c14d](https://github.com/oxface/gloaming/commit/608c14d8687dc595c835b5dcd8e613676f445d10))
* **messaging:** take a typed message's trace context from the current activity ([93f67e3](https://github.com/oxface/gloaming/commit/93f67e3cea64525cd61f15c3e424f36c19e2b0cd)), refs [#390](https://github.com/oxface/gloaming/issues/390)
* **messaging:** type expected contributors as a read-only list ([2cb49d6](https://github.com/oxface/gloaming/commit/2cb49d6dde3f72e15c7e9798b664fcacd38017de)), refs [#403](https://github.com/oxface/gloaming/issues/403)
* name each extension class for the type it extends ([1c52499](https://github.com/oxface/gloaming/commit/1c52499a854d43ba46d897c6082077bed616d240))
* **persistence:** deploy tenant row security only by apply and verify ([37fbb2b](https://github.com/oxface/gloaming/commit/37fbb2b4f482c8c27aea11a1468ed21024e33479))
* **persistence:** take RLS options at registration and declare the setting once ([#310](https://github.com/oxface/gloaming/issues/310)) ([3c1b12a](https://github.com/oxface/gloaming/commit/3c1b12ab097de04ca7ad59f706163f920ac03d5d))
* **reactions:** remove AddReaction's factory overload ([5fd6390](https://github.com/oxface/gloaming/commit/5fd63900a85aa55975f2d09f4221107fe127f1f7))
* **skill:** retire the npm skill package; copy the patterns from a release tag ([#285](https://github.com/oxface/gloaming/issues/285)) ([ee9b511](https://github.com/oxface/gloaming/commit/ee9b5115d1e5660fdd413bc011d285557cd064fe))
* take time, delays and timeouts from TimeProvider ([d39f2fe](https://github.com/oxface/gloaming/commit/d39f2fecd85e414c0a11b99150e119544116ab93))
* **tenancy:** remove EstablishTenantDatabaseContextAsync ([#270](https://github.com/oxface/gloaming/issues/270)) ([798a922](https://github.com/oxface/gloaming/commit/798a922c79e825aa3633a2942d6c8c01d9d56a7d))
* **tenancy:** rename Gloaming.Persistence.* to Gloaming.Tenancy.EntityFrameworkCore[.Postgres] ([3d4125c](https://github.com/oxface/gloaming/commit/3d4125c65c15260878b7c89e08b3b22326b4e333))
* **tenancy:** use one stem for row security ([6279164](https://github.com/oxface/gloaming/commit/627916459bb9374b136755a205e42f7f3b12ade4))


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
