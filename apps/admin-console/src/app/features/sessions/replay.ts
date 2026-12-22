import { JsonValue, SessionEvent, SessionSummary } from '../../core/api/api.models';

/** One transcript line built from an `utterance.final` event, positioned on the recording timeline. */
export interface TranscriptLine {
  id: string;
  turnId: string | null;
  offsetS: number;
  speaker: string;
  text: string;
}

/** A tool call joined with its result (Events tab). */
export interface ToolRow {
  id: string;
  turnId: string | null;
  offsetS: number;
  tool: string;
  args: string;
  ok: boolean | null;
  errorCode: string | null;
  latencyMs: number | null;
  blocked: boolean;
}

/** Per-turn reasoning facts (Reasoning tab). */
export interface TurnRow {
  turnId: string;
  model: string | null;
  promptVersion: string | null;
  totalMs: number | null;
  sttMs: number | null;
  llmMs: number | null;
  ttsMs: number | null;
  toolCalls: number;
}

export interface QualificationRow {
  field: string;
  value: string;
  confidence: number | null;
}

function str(value: JsonValue | undefined): string | null {
  return typeof value === 'string' ? value : null;
}

function num(value: JsonValue | undefined): number | null {
  return typeof value === 'number' && Number.isFinite(value) ? value : null;
}

function display(value: JsonValue | undefined): string {
  if (value === undefined || value === null) return '';
  return typeof value === 'string' ? value : JSON.stringify(value);
}

/** Seconds from the session start (or the first event) to `ts`; never negative. */
export function offsetSeconds(ts: string, origin: number): number {
  const at = Date.parse(ts);
  if (Number.isNaN(at) || Number.isNaN(origin)) return 0;
  return Math.max(0, (at - origin) / 1000);
}

/** Timeline origin: the session's start, else its request time, else the first event. */
export function timelineOrigin(session: SessionSummary, events: readonly SessionEvent[]): number {
  const start = Date.parse(session.started_at ?? session.requested_at);
  const first = events[0];
  return Number.isNaN(start) && first ? Date.parse(first.ts) : start;
}

export function transcriptLines(events: readonly SessionEvent[], origin: number): TranscriptLine[] {
  return events
    .filter((e) => e.type === 'utterance.final')
    .map((e) => ({
      id: e.id,
      turnId: e.turn_id,
      offsetS: offsetSeconds(e.ts, origin),
      speaker: str(e.payload['speaker_name']) ?? e.actor,
      text: str(e.payload['text']) ?? '',
    }));
}

/** Index of the line being spoken at `currentS` (the last line that started at or before it), or -1. */
export function activeLineIndex(lines: readonly TranscriptLine[], currentS: number): number {
  let active = -1;
  for (let i = 0; i < lines.length; i++) {
    const line = lines[i];
    if (line === undefined || line.offsetS > currentS) break;
    active = i;
  }
  return active;
}

/** Tool calls paired with the next result of the same tool in the same turn; guardrail blocks become rows too. */
export function toolRows(events: readonly SessionEvent[], origin: number): ToolRow[] {
  const rows: ToolRow[] = [];
  const open = new Map<string, number>();
  for (const e of events) {
    const tool = str(e.payload['tool']) ?? '';
    const key = `${e.turn_id ?? ''}|${tool}`;
    if (e.type === 'tool.call') {
      open.set(key, rows.length);
      rows.push({
        id: e.id,
        turnId: e.turn_id,
        offsetS: offsetSeconds(e.ts, origin),
        tool,
        args: display(e.payload['args']),
        ok: null,
        errorCode: null,
        latencyMs: null,
        blocked: false,
      });
    } else if (e.type === 'tool.result') {
      const index = open.get(key);
      const ok = typeof e.payload['ok'] === 'boolean' ? e.payload['ok'] : null;
      const result = { ok, errorCode: str(e.payload['error_code']), latencyMs: e.latency_ms };
      const row = index === undefined ? undefined : rows[index];
      if (index !== undefined && row !== undefined) {
        rows[index] = { ...row, ...result };
        open.delete(key);
      } else {
        rows.push({ id: e.id, turnId: e.turn_id, offsetS: offsetSeconds(e.ts, origin), tool, args: '', blocked: false, ...result });
      }
    } else if (e.type === 'guardrail.blocked') {
      rows.push({
        id: e.id,
        turnId: e.turn_id,
        offsetS: offsetSeconds(e.ts, origin),
        tool: `guardrail: ${str(e.payload['kind']) ?? 'rule'}`,
        args: display(e.payload['target']),
        ok: false,
        errorCode: 'FORBIDDEN',
        latencyMs: null,
        blocked: true,
      });
    }
  }
  return rows;
}

/** One row per turn that has a latency record or a tool call, in first-seen order. */
export function turnRows(events: readonly SessionEvent[]): TurnRow[] {
  const turns = new Map<string, TurnRow>();
  const row = (turnId: string): TurnRow => {
    const existing = turns.get(turnId);
    if (existing) return existing;
    const created: TurnRow = {
      turnId,
      model: null,
      promptVersion: null,
      totalMs: null,
      sttMs: null,
      llmMs: null,
      ttsMs: null,
      toolCalls: 0,
    };
    turns.set(turnId, created);
    return created;
  };
  for (const e of events) {
    if (!e.turn_id) continue;
    if (e.type === 'turn.latency') {
      const current = row(e.turn_id);
      turns.set(e.turn_id, {
        ...current,
        totalMs: num(e.payload['total_ms']) ?? e.latency_ms,
        sttMs: num(e.payload['eos_to_stt_ms']),
        llmMs: num(e.payload['stt_to_llm_first_token_ms']),
        ttsMs: num(e.payload['llm_to_tts_first_audio_ms']),
        promptVersion: str(e.payload['prompt_version']) ?? current.promptVersion,
      });
    } else if (e.type === 'tool.call') {
      const current = row(e.turn_id);
      turns.set(e.turn_id, {
        ...current,
        model: str(e.payload['model']) ?? current.model,
        promptVersion: str(e.payload['prompt_version']) ?? current.promptVersion,
        toolCalls: current.toolCalls + 1,
      });
    }
  }
  return [...turns.values()];
}

/** Qualification answers: the brief's `qualification` object wins, else `qualification.recorded` events (latest per field). */
export function qualificationRows(
  events: readonly SessionEvent[],
  briefQualification: Record<string, JsonValue> | undefined,
): QualificationRow[] {
  if (briefQualification && Object.keys(briefQualification).length > 0) {
    return Object.entries(briefQualification).map(([field, value]) => {
      const nested = typeof value === 'object' && value !== null && !Array.isArray(value) ? value : null;
      return {
        field,
        value: nested ? display(nested['value']) : display(value),
        confidence: nested ? num(nested['confidence']) : null,
      };
    });
  }
  const byField = new Map<string, QualificationRow>();
  for (const e of events) {
    if (e.type !== 'qualification.recorded') continue;
    const field = str(e.payload['field']);
    if (!field) continue;
    byField.set(field, { field, value: display(e.payload['value']), confidence: num(e.payload['confidence']) });
  }
  return [...byField.values()];
}

/** `m:ss` (or `h:mm:ss`) for a number of seconds. */
export function formatClock(totalSeconds: number | null | undefined): string {
  if (totalSeconds === null || totalSeconds === undefined || !Number.isFinite(totalSeconds)) return '';
  const s = Math.max(0, Math.floor(totalSeconds));
  const h = Math.floor(s / 3600);
  const m = Math.floor((s % 3600) / 60);
  const sec = String(s % 60).padStart(2, '0');
  return h > 0 ? `${h}:${String(m).padStart(2, '0')}:${sec}` : `${m}:${sec}`;
}
