# 0047. Draw the architecture in Mermaid, next to the text: C4 levels as flowcharts

- **Status:** Accepted
- **Date:** 2026-12-18

## Context

At the end of phase 6 the bank is three processes, two databases, a broker, Valkey and a telemetry pipeline. Someone who sees it for the first time, an interviewer for one, should understand it in five minutes. The README had one ASCII drawing of the monolith.

## Decision

**The C4 model, two levels** ([architecture.md](../architecture.md)): the system context (the bank, its customers, tellers and operators, the mail server) and its containers (gateway, API, Notifications, PostgreSQL, RabbitMQ, Valkey, the telemetry). Beside them a telemetry drawing, and **sequences** for what moves in time: a transfer from the request to the e-mail, in two parts (the request, and what happens after the response), and the move of Notifications.

**Mermaid, in the Markdown file.** GitHub draws it; a change is a readable diff in the same pull request as the code it describes; there is no other tool or exported picture to keep in step.

**C4 levels are drawn as Mermaid flowcharts,** not with Mermaid's C4 diagram type, which puts its boxes on a fixed grid and lets the arrows cross each other. The model is still C4: every box says what it is (`[Container: ASP.NET Core]`), every arrow what it carries (`[AMQP]`).

**Each drawing is short, and a table carries the rest.** The first transfer sequence had 11 participants and was 3,870 pixels wide, on a page of about 900; it was split in two. `Banking.Ops`, a tool that runs and ends, is in a table rather than in the drawing, where its four arrows tangled everything. The tables say what does not fit in a box: how many instances each container runs, which module writes and which takes each event, and what fails at each step of a transfer and why nothing is lost.

All six diagrams were rendered with Mermaid 11 before the commit.

## Alternatives considered

- **draw.io (diagrams.net):** free layout and the C4 shapes, but the file is XML nobody reviews, and an exported image goes stale without anyone seeing it.
- **Mermaid's C4 diagram type:** a fixed grid and crossing arrows.
- **A component level** (inside each module): the module rules are already enforced by the architecture tests ([ADR 0003](0003-modular-monolith-with-ledger-as-posting-engine.md)).

## Consequences

- The README's drawing stays as the short version and links to the diagrams.
- **Known limitations:**
  - **A drawing written by hand gets old.** Code changes and the picture does not; nothing tests that they agree.
  - No deployment diagram: networks and ports are a table in [deployment.md](../deployment.md).
  - Mermaid's layout is automatic; an arrow added in the wrong order can move a box.
