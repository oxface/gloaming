# Wholesale ServiceDefaults

`builder.AddServiceDefaults()` is the sample's native OpenTelemetry and health-check wiring.
The [API](../Api/README.md) calls it when it starts HTTP; its finite setup modes return before
it. The [Worker](../Worker/README.md)'s long-running broker roles call it and add the
`Gloaming.Messaging` trace source and meter. No Gloaming library references this project.

| Registration | Detail |
| --- | --- |
| Logging | OpenTelemetry logging with formatted messages and scopes. |
| Tracing | The application's own source, ASP.NET Core requests except `/health` paths, outgoing HTTP and Npgsql. |
| Metrics | ASP.NET Core, outgoing HTTP, runtime and Npgsql. |
| Export | OTLP, only when `OTEL_EXPORTER_OTLP_ENDPOINT` is set. The [AppHost](../AppHost/README.md) sets it. |
| Health | A `self` check tagged `live`. |

The API maps the health endpoints and adds its own database readiness check. Sampling, log
levels and exporter settings use native OpenTelemetry configuration. This follows the
[native ServiceDefaults pattern](https://aspire.dev/get-started/csharp-service-defaults/) and
needs no AppHost at run time.

The [telemetry tests](../IntegrationTests/Api/TelemetryTests.cs) exercise it with in-memory
exporters around a catalog request and its PostgreSQL commands.
