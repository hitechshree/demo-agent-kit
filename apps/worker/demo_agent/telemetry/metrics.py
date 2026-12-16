"""Worker metrics (04-worker.md section 11, 07-infra-config.md section 4, ADR 0022).

Only measurements that exist inside the worker process are exported from here: per-call latencies and the
provider circuit state. Session-level counts (sessions, tool results, guardrail blocks, cost, tokens, turn
latency) are derived by Core.Api from the session events, because a worker lives for one session and a
counter that a short-lived process exports once never shows an increase in Prometheus.

Export: OTLP (gRPC) to the collector when `OTEL_EXPORTER_OTLP_ENDPOINT` is set, configured by the standard
`OTEL_*` variables (`OTEL_METRIC_EXPORT_INTERVAL`, `OTEL_EXPORTER_OTLP_*`, `OTEL_RESOURCE_ATTRIBUTES`).
Without the endpoint, or with `OTEL_SDK_DISABLED=true`, the OpenTelemetry API stays a no-op.
Instrument names are the Prometheus series names in infra/prometheus/metrics.yaml.
"""

from __future__ import annotations

import os
from collections.abc import Mapping
from dataclasses import dataclass
from functools import lru_cache
from typing import Protocol

import structlog
from opentelemetry import metrics
from opentelemetry.metrics import Meter

log = structlog.get_logger(__name__)

METER_NAME = "demo_agent.worker"
SERVICE_NAME = "worker"
# Milliseconds buckets: fine around the 1.2 s / 1.5 s voice targets, coarse above 5 s.
MS_BUCKETS: tuple[float, ...] = (
    25, 50, 100, 200, 300, 400, 500, 600, 800, 1000, 1200, 1500, 2000, 2500, 3000, 4000, 5000, 7500, 10000,
    20000, 30000,
)  # fmt: skip
MAX_LABEL_LENGTH = 64


def label(value: str) -> str:
    """A bounded label value (labels come from config and provider ids, never from buyer input)."""
    return value[:MAX_LABEL_LENGTH] if value else "unknown"


class WorkerMetrics:
    """The worker's instruments. Create once per meter; recording never raises."""

    def __init__(self, meter: Meter) -> None:
        self._llm_first_token = meter.create_histogram(
            "llm_first_token_ms", unit="ms", description="LLM request to first streamed token",
            explicit_bucket_boundaries_advisory=MS_BUCKETS,
        )  # fmt: skip
        self._tts_first_audio = meter.create_histogram(
            "tts_first_audio_ms", unit="ms", description="TTS request to first audio frame",
            explicit_bucket_boundaries_advisory=MS_BUCKETS,
        )  # fmt: skip
        self._observation_build = meter.create_histogram(
            "observation_build_ms", unit="ms", description="Observation build time",
            explicit_bucket_boundaries_advisory=MS_BUCKETS,
        )  # fmt: skip
        self._circuit = meter.create_gauge(
            "provider_circuit_open", description="1 while the provider's circuit breaker is open"
        )

    def llm_first_token(self, model: str, ms: float) -> None:
        self._llm_first_token.record(max(0.0, ms), {"model": label(model)})

    def tts_first_audio(self, provider: str, ms: float) -> None:
        self._tts_first_audio.record(max(0.0, ms), {"provider": label(provider)})

    def observation_build(self, ms: float) -> None:
        self._observation_build.record(max(0.0, ms))

    def circuit(self, provider: str, is_open: bool) -> None:
        self._circuit.set(1 if is_open else 0, {"provider": label(provider)})


@lru_cache(maxsize=1)
def worker_metrics() -> WorkerMetrics:
    """Instruments on the global meter provider (a proxy until `configure_metrics` installs the SDK one)."""
    return WorkerMetrics(metrics.get_meter(METER_NAME))


class _Shutdown(Protocol):
    def shutdown(self) -> object: ...


@dataclass(frozen=True)
class MetricsExport:
    """Handle of the installed SDK provider; `shutdown` flushes (the worker exits after one session)."""

    enabled: bool
    _provider: _Shutdown | None = None

    def shutdown(self) -> None:
        if self._provider is None:
            return
        try:
            self._provider.shutdown()
        except Exception as exc:  # exit must not fail on a collector outage
            log.warning("metrics.shutdown_failed", reason=type(exc).__name__)


def export_enabled(env: Mapping[str, str]) -> bool:
    if env.get("OTEL_SDK_DISABLED", "").strip().lower() == "true":
        return False
    return bool(
        env.get("OTEL_EXPORTER_OTLP_METRICS_ENDPOINT", "").strip()
        or env.get("OTEL_EXPORTER_OTLP_ENDPOINT", "").strip()
    )


def configure_metrics(
    worker_id: str, region: str, env: Mapping[str, str] | None = None
) -> MetricsExport:  # pragma: no cover - installs the process-wide SDK provider and a network exporter
    """Install the OTLP metrics pipeline when the endpoint is configured; otherwise stay a no-op."""
    env = os.environ if env is None else env
    if not export_enabled(env):
        log.info("metrics.export_disabled")
        return MetricsExport(enabled=False)
    from opentelemetry.exporter.otlp.proto.grpc.metric_exporter import OTLPMetricExporter
    from opentelemetry.sdk.metrics import MeterProvider
    from opentelemetry.sdk.metrics.export import PeriodicExportingMetricReader
    from opentelemetry.sdk.resources import Resource

    resource = Resource.create(
        {"service.name": SERVICE_NAME, "service.instance.id": worker_id, "region": region}
    )
    provider = MeterProvider(
        resource=resource, metric_readers=[PeriodicExportingMetricReader(OTLPMetricExporter())]
    )
    metrics.set_meter_provider(provider)
    log.info("metrics.export_enabled")
    return MetricsExport(enabled=True, _provider=provider)
