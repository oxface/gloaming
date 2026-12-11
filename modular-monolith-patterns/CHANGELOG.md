# Changelog

## [0.2.0](https://github.com/oxface/gloaming/compare/modular-monolith-patterns-v0.1.3...modular-monolith-patterns-v0.2.0) (2026-12-11)


### ⚠ BREAKING CHANGES

* **auditing:** Saving again with unchanged staged audits requires read access to those rows in the original transaction. Use a fresh context for a new operation.

### Bug Fixes

* **auditing:** verify stored staged rows before saving again ([db605f9](https://github.com/oxface/gloaming/commit/db605f928f26e7ade60baa6b7005d03b8ed5f03d))
* **skill:** create installer parents without group or world write ([ff97be8](https://github.com/oxface/gloaming/commit/ff97be8b385e0efa29e2bc5ece6fa3f31355302a))
* **skill:** refuse installer parents that other users can change ([1a4fb18](https://github.com/oxface/gloaming/commit/1a4fb1827b727adb5ba3037295ede5d78027e58b))
* **skill:** stop the skill build and pack:check from following links ([3edbdba](https://github.com/oxface/gloaming/commit/3edbdba8248d764dee092b1360806f779e106df9))

## [0.1.3](https://github.com/oxface/gloaming/compare/modular-monolith-patterns-v0.1.2...modular-monolith-patterns-v0.1.3) (2026-12-08)


### Bug Fixes

* **hooks:** disable hooks for every scratch and fixture Git write ([bd12535](https://github.com/oxface/gloaming/commit/bd12535da87224f176d42a25e0f152b4a9402b7b))
* **release:** qualify exact artifacts before publishing ([f942938](https://github.com/oxface/gloaming/commit/f94293823a02944ef989dd35de4bb73eb2cbcdfb))
* **skill:** isolate install tests from hook Git environments ([f3a3f63](https://github.com/oxface/gloaming/commit/f3a3f633cdeef28bba61ab223618712aebc95bc1))


### Reverts

* roll back unpublished 0.1.3 release metadata ([5adc0d5](https://github.com/oxface/gloaming/commit/5adc0d5fba761dac3806a5f49ebaa453bef965c1))

## [0.1.2](https://github.com/oxface/gloaming/compare/modular-monolith-patterns-v0.1.1...modular-monolith-patterns-v0.1.2) (2026-12-03)


### Bug Fixes

* **ci:** shorten required validation and schedule full native coverage ([259e008](https://github.com/oxface/gloaming/commit/259e0088723c8b04c81661f42beb45414c97282a))

## [0.1.1](https://github.com/oxface/gloaming/compare/modular-monolith-patterns-v0.1.0...modular-monolith-patterns-v0.1.1) (2026-11-29)


### Bug Fixes

* **release:** clarify published skill setup and trusted publishing ([7d9914b](https://github.com/oxface/gloaming/commit/7d9914b7c1bc783f9265168a9c2a4b2cb5d1f57c))

## 0.1.0 (2026-11-28)


### Features

* add durable scheduling and projection capabilities ([7010274](https://github.com/oxface/gloaming/commit/7010274fe1e3884323df0fcec93e2502257a4170))
* gloaming library audit ([329ecee](https://github.com/oxface/gloaming/commit/329ecee56f178f8d111af71acde7c0e10188649e))
* gloaming library audit merge ([329ecee](https://github.com/oxface/gloaming/commit/329ecee56f178f8d111af71acde7c0e10188649e))
