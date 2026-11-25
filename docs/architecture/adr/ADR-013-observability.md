# ADR-013: Observability

- **Status:** Accepted (2026-11-20, on the owner's instruction to make the spec pack implementation-ready)
- **Date:** 2026-11-19
- **Deciders:** project owner

## Context
Constitution XII; BRS §6.3.

## Options considered
Serilog + OpenTelemetry + Prometheus (+ optional Grafana).

## Decision
Structured logs with redaction; OTLP traces and metrics through an OTel collector; Prometheus scrape; RED metrics per endpoint and organization; SLOs and alert rules versioned in the repo. Grafana is optional and separate.

## Consequences
Per-organization labels bound cardinality (limit organization label to top-N, others aggregated).
