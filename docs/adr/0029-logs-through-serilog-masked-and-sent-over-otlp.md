# 0029. Logs: Serilog under ILogger, masked before they leave, sent over OTLP

- **Status:** Accepted. Since [ADR 0045](0045-a-collector-between-the-processes-and-what-reads-them.md) the processes send to an OpenTelemetry Collector, which passes everything on to the dashboard.
- **Date:** 2026-12-02

## Context

Since phase 2 the code has written its logs with `ILogger` and `[LoggerMessage]`, to the console, as plain text. In production:

- A log collector needs fields, not sentences.
- A log line must lead to the request that wrote it.
- Personal data must not reach the logs (KVKK). Until now that depended on each developer's care (phase 4 decided not to log notification texts).

## Decision

- **Serilog sits under `ILogger`.** No log call changed; Serilog only decides what happens to an event once it is written.
  - The console gets readable lines in Development and one compact JSON object per line elsewhere.
  - Levels are configuration (`Serilog:MinimumLevel`). The old `Logging:LogLevel` section was removed, because Serilog does not read it and a setting with no effect is a trap.
  - The static `Log.Logger` is never used (`preserveStaticLogger`). Tests run many hosts in one process, and one host's logs must not reach another's logger.
  - Serilog.AspNetCore 10, not 11: version 11 brings `Microsoft.Extensions.*` 11 packages into a .NET 10 application.
- **Masking runs last, on every event** (`SensitiveDataMasking`, an enricher):
  - An e-mail address inside any value keeps only its first character and its domain (`a***@example.com`). Support finds the customer by user id; the domain is still a useful hint.
  - A property whose name contains `password`, `secret`, `token`, `authorization`, `apikey` or `cookie`, with `_` and `-` ignored and compared ordinally without case, becomes `***`.
    - `Contains` rather than an exact list: the same secret travels under many names (`NewPassword`, `X-Api-Key`). Masking too much is a nuisance; masking too little cannot be undone.
    - The comparison is ordinal: a culture-aware one on a `tr-TR` server turns the `I` of `AUTHORIZATION` into `ı`.
  - It goes inside objects, lists and dictionaries.
  - It runs after the log context is added, so a property pushed into the context is masked too.
  - The pattern runs on `RegexOptions.NonBacktracking`, so no input can make it slow. A timeout would throw, and Serilog writes the event unmasked when an enricher throws.
- **What masking cannot reach is made a rule instead:**
  - **CA2254 is an error,** so a message template is always constant. A value interpolated into the template is not a property and could not be masked.
  - Exceptions are carried as objects and cannot be rewritten. Our own exceptions carry no personal data, and Npgsql's error details stay hidden (no `Include Error Detail`).
- **One event per request**, written when it ends:
  - It carries the method, the route template (not the path), status, elapsed time, user id and trace id.
  - The query string is left out.
  - A 5xx or an exception is an error, `/health` is verbose, everything else is information.
  - The middleware is first in the pipeline, before the exception handler: it times everything, sees the 500 the handler wrote, and an exception is logged once.
- **Every event written during a request carries the user id**, pushed into the log context right after authentication. The user id is a pseudonymous identifier: the logs need it to answer "why did this customer's transfer fail?". Direct identifiers (e-mail, name, national id, card number) never go in.
- **Trace ids come for free:** Serilog adds the current `Activity`'s trace and span ids to every event, so a log line leads to its trace ([ADR 0030](0030-traces-across-the-outbox-and-the-broker.md)).
- **OTLP out, when `OTEL_EXPORTER_OTLP_ENDPOINT` is set.** It is OpenTelemetry's standard variable, so one setting serves logs, traces and metrics. Logs and the OpenTelemetry SDK share one `service.instance.id`, made once per process. Without it a receiver showed one application as two services.
- **Locally, the Aspire Dashboard** (one container from `docker compose`, bound to `127.0.0.1`) receives OTLP and shows logs, traces and metrics on one screen. `launchSettings.json` points `dotnet run` at it; tests send nothing.

## Alternatives considered

- **Serilog with its own pipeline beside OpenTelemetry:** logs and traces go to different places, and linking them is manual work.
- **`ILogger` and OpenTelemetry only:** one package fewer, but no enrichers and no place to make masking a rule.
- **Grafana LGTM, or Jaeger with Prometheus and Grafana, locally:** closer to production, but heavier and with more to set up. The application only speaks OTLP, so moving to one of them changes an address, not code.
- **Serilog's bootstrap logger** for errors before the host starts: it freezes the static logger, which conflicts with many hosts per test process.

## Consequences

- Code keeps writing `ILogger`; the rules live in one place.
- Logs, traces and metrics leave through one protocol to any receiver: Aspire Dashboard locally, Grafana, Elastic or Datadog in production.
- **Known limitations:**
  - Masking knows e-mail addresses and secret names only. Abbreviations such as `pwd`, `pin`, `otp` or `cvv`, national ids, phone numbers, IBANs and card numbers are not covered, because the application has none of them yet. A card module will need a PAN mask (first 6 and last 4, PCI DSS).
  - An object logged without `@` is turned into text by its `ToString()`. A record's `ToString()` prints every member, and a password inside that text is not recognised. Objects are logged with `@`, or not at all.
  - Exception messages and stack traces are not masked.
  - The OTLP sink sends in batches. Measured: the last batch arrived every time, but in 2 of 4 runs only after the host was disposed. A process that exits at once may lose the last few lines. The console is written synchronously.
  - Errors before the host is built go to stderr only.
  - The Aspire Dashboard keeps nothing after a restart and is for development only.
