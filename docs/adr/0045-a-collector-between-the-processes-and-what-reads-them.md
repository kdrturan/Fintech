# 0045. Put an OpenTelemetry Collector between the processes and what reads their telemetry

- **Status:** Accepted
- **Date:** 2026-12-18

## Context

The processes sent their logs, traces and metrics over OTLP straight to the Aspire Dashboard ([ADR 0029](0029-logs-through-serilog-masked-and-sent-over-otlp.md), [ADR 0030](0030-traces-across-the-outbox-and-the-broker.md)). Alarms need a second receiver for the metrics: Prometheus ([ADR 0046](0046-alarms-in-prometheus-tested-like-code.md)). Phase 6 also turned one process into three: the gateway, the API and the Notifications service.

## Decision

**Every process knows one address:** the OpenTelemetry Collector (`otel/opentelemetry-collector` 0.167.0, the core distribution), over OTLP gRPC on port 4317. `OTEL_EXPORTER_OTLP_ENDPOINT` points there: in each process's `launchSettings.json`, and in `deploy/compose.yml`.

**The collector passes everything on unchanged** ([deploy/otel-collector.yml](../../deploy/otel-collector.yml)):

| Signal | To |
|---|---|
| Logs | Aspire Dashboard |
| Traces | Aspire Dashboard |
| Metrics | Aspire Dashboard, and Prometheus over OTLP HTTP (`--web.enable-otlp-receiver`) |

- Prometheus receives metrics rather than scraping the applications. They need no `/metrics` endpoint, and a short-lived instance is not missed between two scrapes. Prometheus turns `service.name` into the label `job` and `service.instance.id` into `instance`.
- RabbitMQ's own numbers (queue lengths, dead letters) are scraped by Prometheus from the broker's plugin. The broker knows how many messages wait right now; our counters know only how many ever arrived.
- No processors, no sampling, no filtering in the collector. Masking stays in the processes ([ADR 0029](0029-logs-through-serilog-masked-and-sent-over-otlp.md)): personal data must never leave them, so it cannot be the collector's job.
- The Aspire Dashboard stays, for looking. Prometheus is for rules.

## Alternatives considered

- **Each process sends to two addresses:** no extra container, but every new receiver changes three programs and their settings. With the collector it changes one file.
- **Prometheus scrapes a `/metrics` endpoint in each process:** another endpoint to keep from the internet, and logs and traces would still need their own road.
- **Vector:** it collects the same signals. The OpenTelemetry Collector speaks OTLP natively and is the reference for the protocol the processes already use.
- **Loki for logs, with Grafana:** a storage and a UI we do not need while the dashboard serves development. A new exporter in the same file, when needed.

## Consequences

- A receiver is added or replaced in one file; the processes do not change.
- One more container, and one more thing that can stop. When it does, nothing reaches the dashboard or Prometheus, and `ProcessNotReporting` goes off for every process ([ADR 0046](0046-alarms-in-prometheus-tested-like-code.md)): the right alarm for the wrong reason, which an operator reads in the collector's log.
- **Known limitations:**
  - **One collector.** It buffers in memory only; what it holds when it stops is lost.
  - The dashboard keeps everything in memory, and Prometheus keeps metrics for its default 15 days, on one disk. Neither is a long-term store.
