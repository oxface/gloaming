# Changelog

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
