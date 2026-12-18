# 0030. Traces: OpenTelemetry, carried across the outbox and the broker

- **Status:** Accepted
- **Date:** 2026-12-02

## Context

A transfer's journey has three loops and three moments:

1. The request writes the change and its event to the outbox.
2. About a second later, a relay publishes the event.
3. Seconds or hours later, a consumer handles it.

Over HTTP, ASP.NET Core continues a trace from the `traceparent` header. Here two gaps break it:

- **The outbox table:** when the relay reads the row, the request's span is long closed and `Activity.Current` is the relay's loop. Only the row can remember the trace.
- **The broker:** the message header is the only way across.

[ADR 0023](0023-rabbitmq-topology-and-idempotent-consumers.md) left messages without trace context.

## Decision

- **The OpenTelemetry SDK records traces and metrics.**
  - Traces: ASP.NET Core, Npgsql, and every `Banking.*` activity source.
  - Metrics: ASP.NET Core, Npgsql, the runtime, and every `Banking.*` meter ([ADR 0031](0031-what-the-bank-measures.md)).
  - Export is over OTLP when `OTEL_EXPORTER_OTLP_ENDPOINT` is set, like the logs ([ADR 0029](0029-logs-through-serilog-masked-and-sent-over-otlp.md)).
  - Logs do not go through the SDK. They go through Serilog, where the masking is; both would send every line twice.
- **The trace crosses the outbox in a column:**
  - `trace_parent` is a new column in the Identity, Ledger and Transfers outboxes.
  - `OutboxMessage.Create` stores the current span's W3C id. The row is made during the change's `SaveChanges`, so that span is the request's. No module code changed.
  - An event written outside any request (the recovery job) has none. Its relay span starts a new trace.
- **The trace crosses the broker in a header:**
  - The relay publishes in a `Producer` span whose parent is the stored `traceparent`. The span stays open until the broker confirms, and becomes an error if the broker refuses.
  - The relay puts that span's id into the message's `traceparent` header. The consumer becomes the publish's child: request → publish → process.
- **The consumer continues from the header.** A `Consumer` span covers the whole delivery: inbox, handler, its SQL, and the ack or reject.
  - Every delivery is a span of its own, so a message that failed five times shows five error spans in one trace.
  - A missing or broken `traceparent` starts a new trace and never fails the message.
- **Sampling keeps work, not noise:**
  - Health probes are not traced, and neither are their database checks.
  - A database command with no parent is dropped: the relays' polling, the recovery job's queries. A parentless request, publish or process span is kept.
  - Otherwise the parent decides (`ParentBased`). A caller who sends `traceparent` with the sampled flag off is still followed: the id travels through the outbox and the broker, so the logs still connect. Nothing is recorded.
- **A failed span records the exception's type only,** never its message or stack trace. Traces do not pass through the log masking, and a message may hold an e-mail or part of a payload. The details are in the masked log under the same trace id.
- **RabbitMQ.Client's own activity sources are not listened to.** They see only the moment of publishing, when the request's trace is no longer current. Listening to them as well would give every publish two spans.

## Alternatives considered

- **No trace across the outbox:** every hop is its own trace, and the link between "POST /transfers" and "the notification was written" is guessed from timestamps.
- **RabbitMQ.Client's instrumentation:** starts from the relay's loop, not from the request.
- **Recording every database command:** the three relays alone make several single-command traces a second, and real requests get lost among them.
- **Recording exceptions on spans** (`RecordException`): useful, but unmasked.

## Consequences

- One trace shows a request, the publishing a second later and every consumer's work, with their SQL. A log line leads to it through the trace id.
- The outbox rows of three modules have one more column.
- **Known limitations:**
  - **A `traceparent` from the internet is trusted,** as ASP.NET Core does by default. A caller can choose its trace id or switch recording off. In production a gateway would start a new trace and link the outside one. *Closed in phase 6:* the gateway drops it and starts its own; the outside one is not linked ([ADR 0043](0043-one-gateway-in-front.md)).
  - Only `traceparent` is carried; `tracestate` and baggage are not.
  - Span names and tags are close to OpenTelemetry's messaging conventions, which are still in development, but not identical to them.
  - Flushing on shutdown was not measured for the SDK.
