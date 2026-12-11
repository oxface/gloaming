# Changelog

## [0.4.0](https://github.com/oxface/gloaming/compare/gloaming-v0.3.0...gloaming-v0.4.0) (2026-12-11)


### ⚠ BREAKING CHANGES

* JsonAdmission.Admit, message envelope construction and event appends reject numbers outside PostgreSQL numeric's range, exponents beyond plus or minus 1,073,741,822, and \u0000 or unpaired surrogate escapes with JsonException. Message envelopes reject business text containing NUL or unpaired surrogates with ArgumentException, and omit trace context that is not a lowercase 55-character W3C parent with at most 512 characters of printable ASCII or tab state. PostgreSQL could not store the rejected values; retained trace context that is now unusable is omitted when an envelope is rebuilt.
* **persistence:** UseRls adds an optional adoption argument, changing its compiled signature. Rebuild consumers against the new package; existing calls keep their source behavior and still reject adopted transactions by default.
* **messaging:** A retained inbox row whose envelope cannot be rebuilt now moves to the dead-letter list with the failure code materialization-failed instead of being retried indefinitely. IInboxFailurePolicy<TDbContext> gains the default interface member DecideMaterializationFailure(InboxMaterializationFailure), which returns that dead-letter decision; consumers with custom inbox failure policies should review it and override it to return RetryAfter where retrying is preferred.
* **agents:** Gloaming.Agents.EntityFrameworkCore, Gloaming.Agents.Workflows.EntityFrameworkCore and Gloaming.Conversations.EntityFrameworkCore depend on Gloaming.EntityFrameworkCore. Their mappings declare the agent-history, agent-checkpoints and conversation-transcript save capabilities, so a context that installs ConfigureGloamingCapabilities must register the matching Add...Validation call or every save fails; contexts without the coordinator keep calling the manual validators. The mappings now bound history Id and ParentId and checkpoint SessionId, CheckpointId and ParentId to 200 characters: add a migration that alters these columns, after checking that no retained value is longer. Store methods and the manual validators now reject keys longer than 200 characters, including MAF checkpoint session IDs and restored history session keys.
* **auditing:** AuditEntry throws JsonException when Details nests more than 64 JSON containers or exceeds 1 MiB of canonical JSON. Selecting Gloaming.Auditing.EntityFrameworkCore now also restores Gloaming.Json.
* **eventsourcing:** IInlineStateRecord no longer declares StreamId. Rows that implement it implicitly keep their own key property and need no change; remove explicit `IInlineStateRecord.StreamId` implementations and read the row's own key property instead of reading StreamId through the interface.
* **auditing:** Saving again with unchanged staged audits requires read access to those rows in the original transaction. Use a fresh context for a new operation.
* **tenancy:** Register HTTP tenant services with AddHttpTenantContext() or a tenancy preset rather than hand-wiring the holder and options. Let ASP.NET Core activate TenantContextMiddleware; its constructor now requires the registered routing guard.
* **tenancy:** Applications that call UseRouting(), UseExceptionHandler() or UseStatusCodePagesWithReExecute() after UseHttpTenantContext() now fail requests that route to an endpoint there. Endpoints using ShortCircuit() or MapShortCircuit() must declare AllowTenantless() unless the default requirement is TenantlessAllowed.
* **eventsourcing:** EventStore.AppendAsync rejects an event payload deeper than 64 nested JSON containers or larger than 1 MiB (1,048,576 bytes) of canonical PostgreSQL jsonb text with JsonException, before tracking any row of the batch. The limit is a fixed internal constant. Stored rows are not rewritten. Feeds over EventStore journals need a page byte limit above 1 MiB; 2 MiB suffices for the supplied StoredEventRecord envelope.

### Features

* **agents:** register AI store guards with the save coordinator ([4263507](https://github.com/oxface/gloaming/commit/4263507b3b2e2025e1f6e97933d6206e1665229a))
* **json:** expose canonical JSON admission in its own package ([17c00e5](https://github.com/oxface/gloaming/commit/17c00e58a2619b34172242d70c2ea67131ba5336))
* **persistence:** accept Guid uuid tenant ownership for PostgreSQL RLS (G1) ([475c939](https://github.com/oxface/gloaming/commit/475c93998b7a144711d06a3266aae75e5c438b45))
* **persistence:** add policy-only RLS tables and a deployed-policy verifier (G2 verifier) ([#160](https://github.com/oxface/gloaming/issues/160)) ([67d0a97](https://github.com/oxface/gloaming/commit/67d0a974255d27d6f7cded8933955c4c14be31ce))
* **persistence:** adopt same-tenant PostgreSQL transactions (G4) ([#186](https://github.com/oxface/gloaming/issues/186)) ([54296f6](https://github.com/oxface/gloaming/commit/54296f628200226e05bc66a9bf336afb22deaac5))
* **persistence:** opt-in connection-scoped PostgreSQL RLS reads (G3, variant A) ([c2e18c5](https://github.com/oxface/gloaming/commit/c2e18c54e5a816b307416a160249edd7511dc954))
* **persistence:** scaffold RLS policies from the model in EF migrations (G2 scaffolding) ([a013581](https://github.com/oxface/gloaming/commit/a0135812937f9ce87618c51b718ff627d060fb30))


### Bug Fixes

* admit only PostgreSQL-storable messages at intake ([#197](https://github.com/oxface/gloaming/issues/197)) ([e894dd0](https://github.com/oxface/gloaming/commit/e894dd05306d1418af54dbee184832d473bc4515))
* align PostgreSQL identifier diagnostics by grammar ([722d2c2](https://github.com/oxface/gloaming/commit/722d2c2fd35df848ded082851cc955952b390f68))
* **auditing:** admit audit details within the JSON admission limits ([89d5d13](https://github.com/oxface/gloaming/commit/89d5d131fcd9016409c3227856c450922e250e3c))
* **auditing:** verify stored staged rows before saving again ([db605f9](https://github.com/oxface/gloaming/commit/db605f928f26e7ade60baa6b7005d03b8ed5f03d))
* **deps:** take .NET 10.0.16 servicing for GHSA-jhxf-6qff-p2jg ([34580fd](https://github.com/oxface/gloaming/commit/34580fd803343ff82a92872fab589e3148f85def))
* **eventsourcing:** bound event payloads at append ([82c592e](https://github.com/oxface/gloaming/commit/82c592e26c36cc21dcacc6521cf57cc357f4138a))
* **eventsourcing:** count feed page bytes in UTF-8 on every server encoding ([1a408fd](https://github.com/oxface/gloaming/commit/1a408fd99e27607d33325d9b877f2fba0ff31d15))
* **eventsourcing:** restore spaces in feed diagnostics ([264e390](https://github.com/oxface/gloaming/commit/264e39007fd418c5689d2b9432307a9be59b2c27))
* **messaging:** recover unreadable retained envelopes ([ba815ce](https://github.com/oxface/gloaming/commit/ba815ce38ed179df28696301efbd7f0813da517c))
* **packages:** describe each package by its capability ([4705635](https://github.com/oxface/gloaming/commit/47056357fd855f1b4cec0f95e875a8a72b61d731))
* **persistence:** reserve 0 in TenantColumnType (G1) ([1f3a1c9](https://github.com/oxface/gloaming/commit/1f3a1c9fabfb5ec2b78e6d4dad8cb3c506baa331))
* **persistence:** unsubscribe open connections when the RLS scope ends (G3) ([19247e4](https://github.com/oxface/gloaming/commit/19247e407e83868647947ad8e2d16a25f8533ca4))
* report blank identifiers using the grammar diagnostic ([6b2329f](https://github.com/oxface/gloaming/commit/6b2329f6c4a0b97e3ba1fdbf2e31133f3312485c))
* **tenancy:** detect short-circuit endpoints by every marker ShortCircuit() adds ([4d7e45f](https://github.com/oxface/gloaming/commit/4d7e45f1fbbd791f6a2f4dfb0378d8a3920754aa))
* **tenancy:** fail closed when routing skips tenant establishment ([ff786db](https://github.com/oxface/gloaming/commit/ff786dbecee8b54545b1aa2334e8473d93255d37))
* **tenancy:** require the routing guard for direct HTTP composition ([f987b46](https://github.com/oxface/gloaming/commit/f987b46209ccdd32ecf46ff7229ecf3c08a8586f))
* **workflows:** honor checkpoint-free turn shutdown ([12e8551](https://github.com/oxface/gloaming/commit/12e855137aea29488b7bbdd31a084ca072e14c32))
* **workflows:** preserve execution failure during cleanup ([b3e7ed8](https://github.com/oxface/gloaming/commit/b3e7ed8dd28b500443feafe430da3c879dfbd80c))
* **workflows:** share the native drain with evaluations ([839e917](https://github.com/oxface/gloaming/commit/839e91737b769c2281c6faf7e2a9aa1d9d5ff207))


### Code Refactoring

* **eventsourcing:** drop the unused inline-state stream identity ([66fb1eb](https://github.com/oxface/gloaming/commit/66fb1eba698b21fd846fd2b130900472b5ec969f))

## [0.3.0](https://github.com/oxface/gloaming/compare/gloaming-v0.2.0...gloaming-v0.3.0) (2026-12-08)


### ⚠ BREAKING CHANGES

* **messaging:** message payloads whose canonical PostgreSQL jsonb text exceeds 1 MiB (1,048,576 bytes) are rejected with JsonException at envelope construction. The limit is a fixed internal constant. Retained rows are not rewritten: find them with octet_length(payload::text) > 1048576 (queries per table in the PostgreSQL messaging README) and drain, dead-letter, cancel or delete them. Over-budget retained due intents and contribution envelopes throw on release or completion until removed.

### Bug Fixes

* **messaging:** bound canonical message payload size at admission ([a866ffb](https://github.com/oxface/gloaming/commit/a866ffbab4adddce3b8e2db7952aae0121539d8f))
* **samples:** bound Wholesale draft orders to 1,000 lines ([aa7f243](https://github.com/oxface/gloaming/commit/aa7f243534ba5f7e3080e9192c0cd1484edcdaf9))
* **samples:** reject inadmissible Delivery broker work without requeue ([57b2152](https://github.com/oxface/gloaming/commit/57b21521685e4bc2554079e3590da3ed13985e5b))
* **samples:** return 409 when a Wholesale draft currency has no allowance ([a7e006d](https://github.com/oxface/gloaming/commit/a7e006d9514571ea187a2c545b0d9ccfc01f3182))
* **samples:** stage Wholesale stock-issue replies only for admitted commands ([1d1bc67](https://github.com/oxface/gloaming/commit/1d1bc67a57a9b5ae0bb8b0b012ea5b205e305a4a))

## [0.2.0](https://github.com/oxface/gloaming/compare/gloaming-v0.1.2...gloaming-v0.2.0) (2026-12-08)


### ⚠ BREAKING CHANGES

* **ci:** npm scripts test:fast, test:ordinary, test:system, test:system:smoke, test:browser, test:architecture, test:application, test:messaging, test:inbox-outbox and check:nx are removed. `npm test` now runs the Fast suite; use test:affected, test:integration and test:wholesale for the other suites. Running `npm test` or `npm run perf` from a capability directory no longer scopes to that directory, and performance reports go to fixed per-suite directories under .artifacts/performance. The Nx target test-dotnet is renamed to test, and the extended-validation.yml, repository-checks.yml and wholesale-runtime.yml workflows are replaced by full-validation.yml and nightly.yml.
* **agents:** Checkpoint writes deeper than 64 containers now throw before saving. Reduce or externalize nested state; explicitly migrate retained over-depth checkpoints with their owning application serializer.

### Bug Fixes

* **agents:** reject checkpoints beyond retained reader depth ([7e66bf1](https://github.com/oxface/gloaming/commit/7e66bf1739ef20594a369fbf06ae454284b1ecf0))
* **ci:** fail the required gate when a ready run is cancelled ([c2b7545](https://github.com/oxface/gloaming/commit/c2b7545be0a5c0065f782fa7cdf715ca5e708abc))
* **ci:** narrow release-only checks and gate publishing ([80bcb41](https://github.com/oxface/gloaming/commit/80bcb41e154ba4f5bded28f7eefed48ca9fbb779))
* **eventsourcing:** scope maintenance evidence to context pool leases ([738698e](https://github.com/oxface/gloaming/commit/738698eafc8d2af385c07275fd5ab8302bff7b98))
* **hooks:** cover removed paths and isolate scratch commits ([6957379](https://github.com/oxface/gloaming/commit/6957379681fb5c745c5b5806c5b996e07a343066))
* **hooks:** disable hooks for every scratch and fixture Git write ([bd12535](https://github.com/oxface/gloaming/commit/bd12535da87224f176d42a25e0f152b4a9402b7b))
* **messaging:** account for unreadable retained inbox deliveries ([8d33e83](https://github.com/oxface/gloaming/commit/8d33e83106284cd3b28ead683ed9865c3a36f1d5))
* **messaging:** isolate inbox provider faults from envelope failures ([5b918ef](https://github.com/oxface/gloaming/commit/5b918ef3efa064d27b33cd650627cfbb6256b9cc))
* **reactions:** preserve separate keyed dispatcher registrations ([df7edde](https://github.com/oxface/gloaming/commit/df7edde9215c89081ae51c24503ea300d7882698))
* **reactions:** reject module tags shared by multiple contexts ([016cc72](https://github.com/oxface/gloaming/commit/016cc72ca72be062b44ad40e3583af3a6c222510))
* **release:** qualify exact artifacts before publishing ([f942938](https://github.com/oxface/gloaming/commit/f94293823a02944ef989dd35de4bb73eb2cbcdfb))
* **release:** refresh proposals when release notes are unchanged ([32d8ff5](https://github.com/oxface/gloaming/commit/32d8ff5a2429ecc460737680d52a38aaaeec686a))
* **repository:** isolate Git fixture tests from hook environments ([f47618c](https://github.com/oxface/gloaming/commit/f47618c6c3e8105f88885d7525f123e835870a2a))


### Reverts

* roll back unpublished 0.1.3 release metadata ([5adc0d5](https://github.com/oxface/gloaming/commit/5adc0d5fba761dac3806a5f49ebaa453bef965c1))


### Code Refactoring

* **ci:** select test suites by name with Nx affected ([5039d92](https://github.com/oxface/gloaming/commit/5039d92bc50468b3b113d81486d4febf2ee17fe2))

## [0.1.2](https://github.com/oxface/gloaming/compare/gloaming-v0.1.1...gloaming-v0.1.2) (2026-12-03)


### Bug Fixes

* **ci:** defer hosted validation on draft pull requests ([f516dc7](https://github.com/oxface/gloaming/commit/f516dc72381fe98178b388044f3dcc8e62c382fb))
* **ci:** shorten required validation and schedule full native coverage ([259e008](https://github.com/oxface/gloaming/commit/259e0088723c8b04c81661f42beb45414c97282a))
* keep private wholesale draft existence o ([#116](https://github.com/oxface/gloaming/issues/116)) ([37d6d26](https://github.com/oxface/gloaming/commit/37d6d269ed7cb4282e489ee3d76a9ff59597453c))
* **tooling:** update Nx to resolve minimatch advisories ([40c8e1e](https://github.com/oxface/gloaming/commit/40c8e1e280eb531295213b466507c75c364d73b6))
* **wholesale:** isolate permanent broker intake failures ([d8ac905](https://github.com/oxface/gloaming/commit/d8ac90565df1571162f14839e13cb7d69ef85bca))

## [0.1.1](https://github.com/oxface/gloaming/compare/gloaming-v0.1.0...gloaming-v0.1.1) (2026-11-29)


### Bug Fixes

* **release:** clarify published skill setup and trusted publishing ([7d9914b](https://github.com/oxface/gloaming/commit/7d9914b7c1bc783f9265168a9c2a4b2cb5d1f57c))

## 0.1.0 (2026-11-28)


### Features

* **access:** accept organization invitations ([a65fc98](https://github.com/oxface/gloaming/commit/a65fc98b9145d9462262069f3388440d89e336e5))
* **access:** add membership suspension and reactivation ([d35b3ee](https://github.com/oxface/gloaming/commit/d35b3ee24205e33244add4c61ee69430b4192454))
* **access:** add organization invitation delivery ([4c16c69](https://github.com/oxface/gloaming/commit/4c16c692304ee1cd8554f26f4ec33f28a7942cb5))
* **access:** administer organization memberships ([b0bc074](https://github.com/oxface/gloaming/commit/b0bc0743d28d8a149076c8e4576622faaa8d5028))
* **access:** complete OIDC invitation acceptance ([8f76f4b](https://github.com/oxface/gloaming/commit/8f76f4ba0a65836c193accbb79890b72ee1b2c89))
* **access:** manage membership lifecycle ([abce9f5](https://github.com/oxface/gloaming/commit/abce9f5ce091ee0c6830204ea848363df1757652))
* add bff identity session ([9491674](https://github.com/oxface/gloaming/commit/9491674a9f9787ca73c0af960195ba7fa3bfd6a1))
* add durable scheduling and projection capabilities ([7010274](https://github.com/oxface/gloaming/commit/7010274fe1e3884323df0fcec93e2502257a4170))
* add explicit EF tenant ownership utilities ([50e7933](https://github.com/oxface/gloaming/commit/50e79330099a478114be6ebf3a04a657b2c4d367))
* add explicit event payload upcasting ([b597717](https://github.com/oxface/gloaming/commit/b59771773d709df59c7c12816e3123c785c12318))
* add explicit HTTP tenant establishment ([cfbac9a](https://github.com/oxface/gloaming/commit/cfbac9aa7bf8d0ef94fce42f30b7673acd4d2179))
* add explicit JSON event serialization ([2a49ef3](https://github.com/oxface/gloaming/commit/2a49ef3baee6403c0fd6015902b0c94b9db49c6d))
* add explicit PostgreSQL command receipts ([fc5c0d2](https://github.com/oxface/gloaming/commit/fc5c0d2d794466ef12f079b6905a60121369f768))
* add explicit sample runtime and native telemetry ([28ee797](https://github.com/oxface/gloaming/commit/28ee79751439ff4efe8cbcdf2c197694944aadf1))
* add module-owned persistence migrations ([f2dcf2b](https://github.com/oxface/gloaming/commit/f2dcf2b58c82cf962376f31c5a3310b9752abe2d))
* add native agent persistence and typed evaluations ([9ea41de](https://github.com/oxface/gloaming/commit/9ea41deb47abe5baba17a45df1a69a70877eaf9d))
* add native event append and EF storage registration ([abcd370](https://github.com/oxface/gloaming/commit/abcd370065e9359184fd3e2dd842e088bfe3dd95))
* add native HTTP actor context integration ([faefc0b](https://github.com/oxface/gloaming/commit/faefc0b11e691632d8022fb3526b6ebd3906ec43))
* add native module event-history reads ([4f4d5b2](https://github.com/oxface/gloaming/commit/4f4d5b24cbb0cfc190100266072f6c3975501898))
* add native state-stored template rehearsal ([8ccf4c8](https://github.com/oxface/gloaming/commit/8ccf4c80fb186e6edb4af0a13edec5d18ceb816d))
* add organization bootstrap ([1fb0127](https://github.com/oxface/gloaming/commit/1fb0127d34b84eded82cdacf105ad8a27099d2c3))
* add organization-scoped access context ([6761c99](https://github.com/oxface/gloaming/commit/6761c99ebee02b5538705eb3e32f90d86c68bc71))
* add persisted Access identity and tenant admission ([20a02be](https://github.com/oxface/gloaming/commit/20a02be4f41db261f9a3c0d8b2c8999f89bb526c))
* add persisted modules and protected profile edits ([31c7a8b](https://github.com/oxface/gloaming/commit/31c7a8b410ec5d6859b98a176a758ce4ad87c59a))
* add standalone execution identity library ([a8e45c9](https://github.com/oxface/gloaming/commit/a8e45c91a46d852e6c590521cc1618aeba6f7a88))
* add versioned profile changes with explicit transactions ([6069c05](https://github.com/oxface/gloaming/commit/6069c054c52eff8d3ea2724deecf62c354e7a32a))
* adopt directory workers with route-fenced outbox claims ([f8b1969](https://github.com/oxface/gloaming/commit/f8b19691acc240e462f000f6813fd84000624305))
* **api:** establish failure contract ([e9cfab5](https://github.com/oxface/gloaming/commit/e9cfab52cdbcc303638701c5141a27c0f5cf061e))
* **auditing:** add explicit transactional accepted-change audit ([18a76f8](https://github.com/oxface/gloaming/commit/18a76f842fa68602b8ca30a519a517bde255dc3b))
* checkpoint bounded event store and consumer proofs ([ab85ec9](https://github.com/oxface/gloaming/commit/ab85ec9ad779b378c076dc0e6ee610ebf7d13696))
* checkpoint native event rebuilding and history reader ([91542a6](https://github.com/oxface/gloaming/commit/91542a650c949800d945ec1e188196205d30617e))
* close local durability and prove Purchasing event sourcing ([1358e57](https://github.com/oxface/gloaming/commit/1358e572ee1226cf70bd935e147482fd665b69b5))
* durable inbox ([0f4d8bf](https://github.com/oxface/gloaming/commit/0f4d8bf066858990eb478e01e419123691f2c859))
* enforce same-tenant customer relationships ([d67c7fc](https://github.com/oxface/gloaming/commit/d67c7fca7d65fdfd3a251147714249c86d7df3d8))
* establish modular monolith skeleton ([3d74d4f](https://github.com/oxface/gloaming/commit/3d74d4f1b6eefc5c3da84dff28d8291e28369f62))
* establish PostgreSQL persistence baseline ([2ba4eff](https://github.com/oxface/gloaming/commit/2ba4effa3e18fbf834b662751306056188c9cd90))
* **event-sourcing:** add explicit aggregate regeneration ([54ebe8d](https://github.com/oxface/gloaming/commit/54ebe8de9fac0a002b50551e146cb8741b57d21b))
* generate Catalog decisions and optional report worker ([1b5f4f7](https://github.com/oxface/gloaming/commit/1b5f4f7ede75104e0a8c2046ee0db70b7907a360))
* gloaming library audit ([329ecee](https://github.com/oxface/gloaming/commit/329ecee56f178f8d111af71acde7c0e10188649e))
* gloaming library audit merge ([329ecee](https://github.com/oxface/gloaming/commit/329ecee56f178f8d111af71acde7c0e10188649e))
* integrate canonical Directory adoption and route selection ([10d938f](https://github.com/oxface/gloaming/commit/10d938f986a7172a1f8061a2bb84839c561455aa))
* integrate Catalog template and projection assessment ([7dba525](https://github.com/oxface/gloaming/commit/7dba525c18df60b21941c8d7dcc13efb15eead03))
* integrate Dispatch directory population and review corrections ([8f42f39](https://github.com/oxface/gloaming/commit/8f42f395ed7f33a003923e3d0660b4b5085f53dc))
* **inventory:** add atomic stock position projection rebuild ([d0699ed](https://github.com/oxface/gloaming/commit/d0699edd8b6626383f89473572e60bcee634cc88))
* **inventory:** add durable stock reservation receiver ([0590bfd](https://github.com/oxface/gloaming/commit/0590bfd91f59fdc0439a3f19fb8d4a6d3ac5d7b1))
* **inventory:** add event-sourced stock position proof ([e8f64b2](https://github.com/oxface/gloaming/commit/e8f64b2465ae3249f9fcb7222460e76056214712))
* **inventory:** add immutable stock quantity corrections ([fe684d2](https://github.com/oxface/gloaming/commit/fe684d22a6a196b47f6376c566f41946acc9e523))
* **inventory:** add reference data administration ([f3d819a](https://github.com/oxface/gloaming/commit/f3d819a935ed93d6fac38c5c1fd89e74fa5ba0c8))
* **inventory:** add temporal stock position reads and history ([cd5f2dc](https://github.com/oxface/gloaming/commit/cd5f2dca0ddaab38283e84f7bd2d869ad3098c8d))
* **inventory:** recover retained outcome delivery ([dace223](https://github.com/oxface/gloaming/commit/dace223526d2583f00e28d0601d1a890ef56a549))
* **inventory:** release reservations durably ([b43ff8b](https://github.com/oxface/gloaming/commit/b43ff8b8179273e7ffad5196e020d2972b7aa09d))
* **messaging:** add durable inbox intake and local processing ([ecab884](https://github.com/oxface/gloaming/commit/ecab884c18775cae21608c2428d6620fe57f79f5))
* **messaging:** add durable message observability ([4c0e0c5](https://github.com/oxface/gloaming/commit/4c0e0c5623f2433277fa306d4eafa45fc48da51f))
* **messaging:** add inbox dead-letter inspection ([57dfeb3](https://github.com/oxface/gloaming/commit/57dfeb3d1b6f353e0168749325a6456d39e398a9))
* **messaging:** add module-owned operational signals ([2890c93](https://github.com/oxface/gloaming/commit/2890c9301fab86665ffb3f286efc053dd54bb073))
* **messaging:** add module-owned transactional outbox ([beafa4e](https://github.com/oxface/gloaming/commit/beafa4e813a4572bcfbf0bbc49bcb0b919558485))
* **messaging:** add module-owned transactional outbox ([2d7a865](https://github.com/oxface/gloaming/commit/2d7a8652eba2157463e290848e798c868d11e645))
* **messaging:** add native RabbitMQ session lifecycle ([790a8b7](https://github.com/oxface/gloaming/commit/790a8b76b7a519039f61434f330d2ed1b07d70e9))
* **messaging:** add processed inbox retention ([2e1ffac](https://github.com/oxface/gloaming/commit/2e1ffac51fb39766e1c206eeed8b6d63e2764961))
* **messaging:** demonstrate separate worker hosts ([94ca57a](https://github.com/oxface/gloaming/commit/94ca57a504af290a4f51598d1bb952916b91ef4b))
* **messaging:** prove queued message schema compatibility ([eeaa25b](https://github.com/oxface/gloaming/commit/eeaa25b6f44c067db0f95382aa517adefae737bd))
* **messaging:** recover failed inbox deliveries ([4c85ac7](https://github.com/oxface/gloaming/commit/4c85ac71bb1aaed9cf9766fb3f237cc622486d84))
* **operations:** observe fulfilment and prove fault recovery ([4dc7db0](https://github.com/oxface/gloaming/commit/4dc7db0af3ddc2e0a57ec819fb691bc60d08ddba))
* **operations:** observe Purchasing bootstrap readiness and failures ([3e46c40](https://github.com/oxface/gloaming/commit/3e46c4027434152e7062a99ddd36907e653cc297))
* outbox completed retention ([#41](https://github.com/oxface/gloaming/issues/41)) ([86331de](https://github.com/oxface/gloaming/commit/86331dee74f5faf1186e16edd38866afc200e1cd))
* populate Dispatch directory from Sales public state ([136bcb6](https://github.com/oxface/gloaming/commit/136bcb63eac06d27a7a335f7eaea903a5b83c9ee))
* prove real OIDC browser journeys ([dc3ac3b](https://github.com/oxface/gloaming/commit/dc3ac3b7c26ee6f2c05a0cbcbef5a6d64b87e96d))
* **purchasing:** add durable replenishment receiver and queries ([b5c0a8b](https://github.com/oxface/gloaming/commit/b5c0a8b4550b3faa68c81cc7d1206b92a3f738af))
* **purchasing:** bootstrap stock item references with durable live updates ([12f271b](https://github.com/oxface/gloaming/commit/12f271bbacd11ee01e9511ec3f9e04f645d06df8))
* **purchasing:** prove projection recovery and explicit reconciliation ([c620188](https://github.com/oxface/gloaming/commit/c6201884b62c6906b82c2f8ee121866035f19be9))
* replay experiment ([de3ae3d](https://github.com/oxface/gloaming/commit/de3ae3dbed878217a0aad9a89642b99618c0ac59))
* rls ([4633355](https://github.com/oxface/gloaming/commit/46333557514a99cc24554daec7cf04d623187fe0))
* **sales:** add draft orders with immutable inventory snapshots ([179e875](https://github.com/oxface/gloaming/commit/179e8750fad4bb9c98bf376c47074c96df13096c))
* **sales:** add durable order fulfilment round trip ([80190d0](https://github.com/oxface/gloaming/commit/80190d0c94b62dfd1762ceabbc0f2163dade41e6))
* **sales:** add organization-scoped customer creation and lookup ([c45158c](https://github.com/oxface/gloaming/commit/c45158c89b2a6c82e3498ab8c9c715eea04a5f63))
* **sales:** adopt optional tenant RLS in HTTP requests ([521e9b3](https://github.com/oxface/gloaming/commit/521e9b3d849bfd59a647b7b94195b54c4d3ae723))
* **sales:** approve orders and initialize fulfilment ([a877692](https://github.com/oxface/gloaming/commit/a8776923a54c114fb22bdd93aaae082570df51f0))
* **sales:** cancel orders with durable reservation compensation ([a2f4e55](https://github.com/oxface/gloaming/commit/a2f4e55bd7f576d3e2bc3fe779ecbefdc0fab70e))
* **sales:** complete replenishment round trip ([dd41eaf](https://github.com/oxface/gloaming/commit/dd41eafeeb5916ea2e4d202b8fc1f72daaccc61f))
* **sales:** enforce scoped draft resource permissions ([b2f0d01](https://github.com/oxface/gloaming/commit/b2f0d01a988eaaae551f6b6885dd1d8afdb65267))
* **sales:** manage membership approval authority ([41f1cc2](https://github.com/oxface/gloaming/commit/41f1cc2b6a86f8f4bfe3f92fdc2f8dd35a802828))
* **sales:** submit orders and expose curated activity ([6ec720e](https://github.com/oxface/gloaming/commit/6ec720e20fa40d1614cb649f3ee5ad8dc584a8e7))
* **samples:** add optional Aspire Sales RLS provisioning ([192fe7d](https://github.com/oxface/gloaming/commit/192fe7d24286189909d378d090af1681d928b224))
* **samples:** process admitted Sales replies under RLS ([24cd3c2](https://github.com/oxface/gloaming/commit/24cd3c21ee75152248cb8b0c1fb8c7b66f0231e3))
* **samples:** restrict Sales outbox dispatch credentials ([087a008](https://github.com/oxface/gloaming/commit/087a0085b7d62ffb7e3405a9ce19c292c7c3ddad))
* **tenancy:** add transaction-local PostgreSQL RLS capabilities ([635cb5b](https://github.com/oxface/gloaming/commit/635cb5b04ff287e6a4a7e0733acf075dee1dc273))
* v1 integration ([1582e77](https://github.com/oxface/gloaming/commit/1582e77849088e243881c82a37c0a42b2a11a322))
* v1 integration ([1582e77](https://github.com/oxface/gloaming/commit/1582e77849088e243881c82a37c0a42b2a11a322))
* validate selected event history ranges ([4cc12a1](https://github.com/oxface/gloaming/commit/4cc12a1cdc492d38f04c29241eaa25d87f6103c4))
* **workflow:** add durable stock-issue request coordination ([161a33e](https://github.com/oxface/gloaming/commit/161a33e4bea9fa7b46a9ad7f0af71daf3ffc7011))
* workflows ([d674e39](https://github.com/oxface/gloaming/commit/d674e39a95f4aec8fa617b3382d423dc748bf166))
* **workflows:** prove persisted deployment continuity ([fa03a5e](https://github.com/oxface/gloaming/commit/fa03a5e0161096fda5c60efd8b572216f2709ddf))


### Bug Fixes

* align consolidated proof jobs with CI dependency paths ([1eb3865](https://github.com/oxface/gloaming/commit/1eb3865e76de058af053a6c684474a11aec13daf))
* ci issues ([6822199](https://github.com/oxface/gloaming/commit/6822199402a1f9aadff1b5a8961fdcdf5f464d66))
* **ci:** keep package entry-point tests with release tooling ([9be42c2](https://github.com/oxface/gloaming/commit/9be42c28b61c2a00a4ab113c83f779e1e950bd31))
* **ci:** scope checks with paths-filter ([0aa69de](https://github.com/oxface/gloaming/commit/0aa69de2a4adcfc0a02e918c3604d3bbfa2de6d9))
* **ci:** scope checks with paths-filter ([c7fb888](https://github.com/oxface/gloaming/commit/c7fb8883e2e06ce16e1dc803a0b8c3721bad2908))
* **command-receipts:** validate stored save participation ([4f79947](https://github.com/oxface/gloaming/commit/4f7994785b123919ec80cd7787604d6d572040ec))
* complete product user identity at sign-in ([24ccf25](https://github.com/oxface/gloaming/commit/24ccf256ff09043762b3632487984cd7988f1e5a))
* complex non jsonb properties ([d037f56](https://github.com/oxface/gloaming/commit/d037f56ffcc97eaf40101a07d124ea7855e239b5))
* deps ([28b0fd4](https://github.com/oxface/gloaming/commit/28b0fd457a1565b7f7d1628624cd62b1d1d5f340))
* **event-sourcing:** parameterize reads and prove package adoption ([7ed28fd](https://github.com/oxface/gloaming/commit/7ed28fd1ba609e42ee4f6c8f473fcb6b4275387f))
* fix tests ([7bf6acd](https://github.com/oxface/gloaming/commit/7bf6acd14a8afffbbdd0087a2aaa46c87079f9a0))
* fixed dependencies ([ebca56d](https://github.com/oxface/gloaming/commit/ebca56df94ef4679276ee56545ecc723f3642606))
* more ci fixes ([d63091c](https://github.com/oxface/gloaming/commit/d63091c9347ec46949b6f591a84b3eeea21402b9))
* nx fixes ([0a8cc6c](https://github.com/oxface/gloaming/commit/0a8cc6c2ea03370de748820772ccb6810c911e17))
* reject incomplete directory withdrawals and clarify population contract ([96fac7b](https://github.com/oxface/gloaming/commit/96fac7bfe564f7b462177a860efbb71df3ba27e4))
* render README links during native package builds ([4eda8d0](https://github.com/oxface/gloaming/commit/4eda8d05a4287e5f6cd0d6eea6219933f5f17563))
* tighten save validation and consumer checks ([54d2acb](https://github.com/oxface/gloaming/commit/54d2acb723d5a9c9a5b067e7e1b6e9f098613e7c))
* tighten save validation and consumer checks ([#57](https://github.com/oxface/gloaming/issues/57)) ([9c0e0ca](https://github.com/oxface/gloaming/commit/9c0e0ca5da40463e96fa0f15ac8436b962121b4f))
* **workflows:** verify stored save participation ([8d1f374](https://github.com/oxface/gloaming/commit/8d1f3742ee97fa642c8b8078d9a2914613d869e8))

## Changelog

Release Please maintains the reviewed entries for the Gloaming NuGet train here.
The first planned public release is 0.1.0. Package versions are independent of the
stable CLR assembly identity described in the [compatibility contract](docs/compatibility.md).
