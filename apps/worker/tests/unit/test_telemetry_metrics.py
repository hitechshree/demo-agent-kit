"""Worker metrics (telemetry/metrics.py) and cost accounting per component (session/costs.py), ADR 0022."""

from __future__ import annotations

from collections.abc import AsyncIterator, Sequence
from pathlib import Path
from typing import Any

import pytest
from opentelemetry.sdk.metrics import MeterProvider
from opentelemetry.sdk.metrics.export import InMemoryMetricReader

from demo_agent.providers.llm import ChatMessage, LlmResponse, ToolSpec
from demo_agent.session.costs import DEFAULT_PRICES_FILE, PriceTable, TokenPrice, UsageMeter, load_prices
from demo_agent.session.recovery import CircuitBreaker, LlmGuard
from demo_agent.telemetry.metrics import (
    MS_BUCKETS,
    MetricsExport,
    WorkerMetrics,
    configure_metrics,
    export_enabled,
    label,
    worker_metrics,
)


@pytest.fixture
def reader() -> InMemoryMetricReader:
    return InMemoryMetricReader()


@pytest.fixture
def wm(reader: InMemoryMetricReader) -> WorkerMetrics:
    return WorkerMetrics(MeterProvider(metric_readers=[reader]).get_meter("test"))


def points(reader: InMemoryMetricReader) -> dict[str, list[Any]]:
    data = reader.get_metrics_data()
    out: dict[str, list[Any]] = {}
    if data is None:
        return out
    for rm in data.resource_metrics:
        for sm in rm.scope_metrics:
            for m in sm.metrics:
                out.setdefault(m.name, []).extend(m.data.data_points)
    return out


# ----- instruments -----


def test_histograms_record_with_bounded_labels_and_ms_buckets(
    wm: WorkerMetrics, reader: InMemoryMetricReader
) -> None:
    wm.llm_first_token("ollama/qwen3:4b", 420.5)
    wm.llm_first_token("x" * 200, -3)
    wm.tts_first_audio("piper", 180)
    wm.observation_build(35)
    got = points(reader)
    llm = {p.attributes["model"]: p for p in got["llm_first_token_ms"]}
    assert llm["ollama/qwen3:4b"].sum == 420.5 and llm["x" * 64].sum == 0
    assert tuple(llm["ollama/qwen3:4b"].explicit_bounds) == MS_BUCKETS
    assert got["tts_first_audio_ms"][0].attributes == {"provider": "piper"}
    assert got["observation_build_ms"][0].count == 1


def test_circuit_gauge_follows_the_breaker(wm: WorkerMetrics, reader: InMemoryMetricReader) -> None:
    now = [0.0]
    breaker = CircuitBreaker(threshold=2, window_s=30, cooldown_s=10, clock=lambda: now[0], metrics=wm)
    breaker.failure("openai")
    breaker.failure("openai")
    assert breaker.is_open("openai")
    assert points(reader)["provider_circuit_open"][0].value == 1
    now[0] = 11.0
    assert not breaker.is_open("openai")
    assert points(reader)["provider_circuit_open"][0].value == 0


class StreamingProvider:
    async def complete(
        self, model: str, messages: Sequence[ChatMessage], tools: Sequence[ToolSpec] = ()
    ) -> LlmResponse:
        return LlmResponse(text="ok", tool_calls=(), model=model)

    async def stream_text(self, model: str, messages: Sequence[ChatMessage]) -> AsyncIterator[str]:
        for delta in ("Hel", "lo"):
            yield delta


async def test_stream_records_first_token_latency(wm: WorkerMetrics, reader: InMemoryMetricReader) -> None:
    guard = LlmGuard(StreamingProvider(), metrics=wm)
    text = "".join([d async for d in guard.stream("p/m", [])])
    assert text == "Hello"
    (point,) = points(reader)["llm_first_token_ms"]
    assert point.attributes == {"model": "p/m"} and point.count == 1


def test_default_instruments_are_shared_and_noop_without_sdk() -> None:
    assert worker_metrics() is worker_metrics()
    worker_metrics().llm_first_token("p/m", 1)  # proxy meter: never raises


def test_export_enabled_only_with_an_endpoint() -> None:
    assert not export_enabled({})
    assert not export_enabled({"OTEL_EXPORTER_OTLP_ENDPOINT": "  "})
    assert export_enabled({"OTEL_EXPORTER_OTLP_ENDPOINT": "http://otel-collector:4317"})
    assert export_enabled({"OTEL_EXPORTER_OTLP_METRICS_ENDPOINT": "http://c:4317"})
    assert not export_enabled({"OTEL_EXPORTER_OTLP_ENDPOINT": "http://c:4317", "OTEL_SDK_DISABLED": "TRUE"})
    export = configure_metrics("w-1", "in", env={})
    assert not export.enabled
    export.shutdown()  # nothing installed: no-op


def test_export_shutdown_flushes_and_swallows_errors() -> None:
    class Provider:
        calls = 0

        def shutdown(self) -> None:
            Provider.calls += 1
            raise RuntimeError("collector down")

    MetricsExport(enabled=True, _provider=Provider()).shutdown()
    assert Provider.calls == 1


def test_label_bounds_and_defaults() -> None:
    assert label("") == "unknown" and label("a" * 70) == "a" * 64


# ----- cost per component -----


def write(tmp_path: Path, text: str) -> Path:
    path = tmp_path / "prices.yaml"
    path.write_text(text, encoding="utf-8")
    return path


def test_load_prices_reads_optional_component_sections(tmp_path: Path) -> None:
    table = load_prices(
        write(
            tmp_path,
            "version: 2\nllm:\n  a/m: {input_per_mtok: 1, output_per_mtok: 2}\n"
            "stt:\n  deepgram: {per_minute: 0.006}\ntts:\n  cartesia: {per_mchar: 30}\n"
            "meeting: {per_minute: 0.01}\n",
        )
    )
    assert table.version == 2 and table.stt == {"deepgram": 0.006} and table.tts == {"cartesia": 30.0}
    assert table.meeting_per_minute == 0.01
    shipped = load_prices(DEFAULT_PRICES_FILE)
    local = {"faster_whisper", "vosk", "piper", "kokoro"}  # local engines are free; vendors are priced
    shipped_units = {**shipped.stt, **shipped.tts}
    assert shipped.stt and shipped.tts and all(shipped_units[k] == 0 for k in local)
    assert shipped.stt["sarvam"] > 0 and shipped.tts["sarvam"] > 0  # ADR 0036


@pytest.mark.parametrize(
    "extra",
    [
        "stt: [1]\n",
        "stt:\n  x: {per_minute: -1}\n",
        "tts:\n  x: 5\n",
        "meeting: {per_minute: nope}\n",
        "meeting: 3\n",
    ],
)
def test_load_prices_rejects_malformed_component_prices(tmp_path: Path, extra: str) -> None:
    with pytest.raises(ValueError):
        load_prices(write(tmp_path, "llm: {}\n" + extra))


def test_breakdown_prices_every_component() -> None:
    meter = UsageMeter()
    meter.llm("a/m", 1_000_000, 500_000)
    meter.stt("deepgram", 120)
    meter.stt("deepgram", -5)
    meter.tts("cartesia", 100_000)
    meter.tts("cartesia", -1)
    meter.meeting_minutes = 10
    prices = PriceTable(
        version=1,
        llm={"a/m": TokenPrice(1.0, 2.0)},
        stt={"deepgram": 0.006},
        tts={"cartesia": 30.0},
        meeting_per_minute=0.01,
    )
    b = meter.breakdown(prices)
    assert b.components == {"llm": 2.0, "stt": 0.012, "tts": 3.0, "meeting": 0.1}
    assert b.complete and b.total == pytest.approx(5.112)
    assert meter.cost_usd(prices) == (b.total, True)
    assert meter.stt_seconds == 120 and meter.tts_chars == 100_000
    assert meter.token_totals() == {"a/m": (1_000_000, 500_000)}


def test_breakdown_is_incomplete_for_unpriced_or_unattributed_units() -> None:
    prices = PriceTable(version=1, llm={})
    stt = UsageMeter()
    stt.stt("unknown-stt", 60)
    assert not stt.breakdown(prices).complete
    tts = UsageMeter()
    tts.tts("unknown-tts", 10)
    assert not tts.breakdown(prices).complete
    meeting = UsageMeter(meeting_minutes=1)
    assert not meeting.breakdown(prices).complete
    unattributed = UsageMeter(stt_seconds=5)
    assert not unattributed.breakdown(prices).complete
    assert not unattributed.breakdown(None).complete
    assert UsageMeter().breakdown(None).complete
