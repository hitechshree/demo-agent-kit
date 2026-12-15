"""End-of-session artefacts (04-worker.md section 1, `ending`): transcript, action log, recording.

Built from the redacted session events, uploaded under `tenants/<tenant_id>/sessions/<session_id>/`. A failed
upload
leaves that ref empty; it never blocks SessionCompleted.
"""

from __future__ import annotations

import asyncio
import json
from collections.abc import Sequence
from dataclasses import dataclass
from pathlib import Path
from uuid import UUID

import structlog

from demo_agent.contracts.models import SessionEvent, SessionEventType
from demo_agent.providers.object_store import ObjectStore, ObjectStoreError, artefact_key

log = structlog.get_logger(__name__)

ACTION_TYPES = frozenset(
    {
        SessionEventType.tool_call,
        SessionEventType.tool_result,
        SessionEventType.guardrail_blocked,
        SessionEventType.playbook_started,
        SessionEventType.playbook_step,
        SessionEventType.playbook_finished,
    }
)


@dataclass(frozen=True)
class ArtefactRefs:
    transcript_ref: str | None = None
    action_log_ref: str | None = None
    recording_ref: str | None = None


def transcript_json(events: Sequence[SessionEvent]) -> bytes:
    turns = [
        {
            "ts": e.ts.isoformat(),
            "turn_id": e.turn_id,
            "actor": e.actor.value,
            "text": e.payload.get("text", ""),
            "language": e.payload.get("language"),
            "speaker_name": e.payload.get("speaker_name"),
        }
        for e in events
        if e.type is SessionEventType.utterance_final
    ]
    return json.dumps({"turns": turns}, ensure_ascii=False).encode("utf-8")


def action_log_jsonl(events: Sequence[SessionEvent]) -> bytes:
    lines = (e.model_dump_json(exclude_none=True) for e in events if e.type in ACTION_TYPES)
    return "".join(f"{line}\n" for line in lines).encode("utf-8")


async def _put(store: ObjectStore, key: str, data: bytes | Path, content_type: str) -> str | None:
    try:
        if isinstance(data, Path):
            return await store.put_file(key, data, content_type)
        return await store.put_bytes(key, data, content_type)
    except (ObjectStoreError, OSError) as exc:
        log.warning("artefact.upload_failed", key=key.rsplit("/", 1)[-1], reason=type(exc).__name__)
        return None


async def upload_artefacts(
    store: ObjectStore,
    tenant_id: UUID,
    session_id: UUID,
    events: Sequence[SessionEvent],
    recording: Path | None,
) -> ArtefactRefs:
    transcript = await _put(
        store,
        artefact_key(tenant_id, session_id, "transcript.json"),
        transcript_json(events),
        "application/json",
    )
    actions = await _put(
        store,
        artefact_key(tenant_id, session_id, "actions.jsonl"),
        action_log_jsonl(events),
        "application/x-ndjson",
    )
    video = None
    if recording is not None and await asyncio.to_thread(recording.is_file):
        video = await _put(
            store, artefact_key(tenant_id, session_id, "recording.webm"), recording, "video/webm"
        )
    return ArtefactRefs(transcript_ref=transcript, action_log_ref=actions, recording_ref=video)
