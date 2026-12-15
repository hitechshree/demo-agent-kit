import { SessionEvent } from '../../core/api/api.models';
import { session } from '../../../testing/fakes';
import {
  activeLineIndex,
  formatClock,
  offsetSeconds,
  qualificationRows,
  timelineOrigin,
  toolRows,
  transcriptLines,
  turnRows,
} from './replay';

let n = 0;
function ev(type: string, seconds: number, payload: SessionEvent['payload'], extra: Partial<SessionEvent> = {}): SessionEvent {
  n++;
  return {
    id: `e${n}`,
    turn_id: 't_0001',
    ts: new Date(Date.parse('2026-12-01T10:00:00Z') + seconds * 1000).toISOString(),
    type,
    actor: 'agent',
    payload,
    latency_ms: null,
    ...extra,
  };
}

const origin = Date.parse('2026-12-01T10:00:00Z');

describe('replay', () => {
  it('builds transcript lines with offsets and speakers', () => {
    const events = [
      ev('utterance.final', 2, { text: 'Show me reports', speaker_name: 'Priya' }, { actor: 'visitor' }),
      ev('tool.call', 3, { tool: 'navigate' }),
      ev('utterance.final', 5, { text: 'Here they are' }),
    ];
    const lines = transcriptLines(events, origin);
    expect(lines.map((l) => [l.offsetS, l.speaker, l.text])).toEqual([
      [2, 'Priya', 'Show me reports'],
      [5, 'agent', 'Here they are'],
    ]);
    expect(activeLineIndex(lines, 0)).toBe(-1);
    expect(activeLineIndex(lines, 3)).toBe(0);
    expect(activeLineIndex(lines, 99)).toBe(1);
  });

  it('pairs tool calls with results and lists guardrail blocks', () => {
    const events = [
      ev('tool.call', 1, { tool: 'click', args: { element_id: 'e1' }, model: 'm1' }),
      ev('tool.result', 2, { tool: 'click', ok: false, error_code: 'ELEMENT_NOT_FOUND' }, { latency_ms: 640 }),
      ev('tool.result', 3, { tool: 'observe', ok: true }),
      ev('guardrail.blocked', 4, { kind: 'element', target: 'Delete account' }),
    ];
    const rows = toolRows(events, origin);
    expect(rows).toHaveLength(3);
    expect(rows[0]).toMatchObject({ tool: 'click', ok: false, errorCode: 'ELEMENT_NOT_FOUND', latencyMs: 640 });
    expect(rows[0]?.args).toBe('{"element_id":"e1"}');
    expect(rows[1]).toMatchObject({ tool: 'observe', ok: true });
    expect(rows[2]).toMatchObject({ blocked: true, errorCode: 'FORBIDDEN', args: 'Delete account' });
  });

  it('summarises turns with model, prompt version and latency parts', () => {
    const events = [
      ev('tool.call', 1, { tool: 'navigate', model: 'gpt-x', prompt_version: 'agent@3' }),
      ev('tool.call', 2, { tool: 'observe' }),
      ev('turn.latency', 3, { total_ms: 900, eos_to_stt_ms: 100, stt_to_llm_first_token_ms: 500, llm_to_tts_first_audio_ms: 300 }),
      ev('turn.latency', 4, {}, { turn_id: 't_0002', latency_ms: 700 }),
      ev('utterance.final', 5, { text: 'no turn' }, { turn_id: null }),
    ];
    expect(turnRows(events)).toEqual([
      { turnId: 't_0001', model: 'gpt-x', promptVersion: 'agent@3', totalMs: 900, sttMs: 100, llmMs: 500, ttsMs: 300, toolCalls: 2 },
      { turnId: 't_0002', model: null, promptVersion: null, totalMs: 700, sttMs: null, llmMs: null, ttsMs: null, toolCalls: 0 },
    ]);
  });

  it('prefers the brief for qualification, else the latest recorded event per field', () => {
    const events = [
      ev('qualification.recorded', 1, { field: 'team_size', value: 10, confidence: 0.5 }),
      ev('qualification.recorded', 2, { field: 'team_size', value: 12, confidence: 0.9 }),
      ev('qualification.recorded', 3, { value: 'no field' }),
    ];
    expect(qualificationRows(events, undefined)).toEqual([{ field: 'team_size', value: '12', confidence: 0.9 }]);
    expect(qualificationRows(events, { role: 'CFO', budget: { value: '10k', confidence: 0.7 } })).toEqual([
      { field: 'role', value: 'CFO', confidence: null },
      { field: 'budget', value: '10k', confidence: 0.7 },
    ]);
  });

  it('computes the timeline origin and offsets defensively', () => {
    expect(timelineOrigin(session(), [])).toBe(origin);
    const bad = session({ started_at: null, requested_at: 'not a date' });
    expect(timelineOrigin(bad, [ev('x', 7, {})])).toBe(origin + 7000);
    expect(offsetSeconds('nope', origin)).toBe(0);
    expect(offsetSeconds('2026-12-01T09:59:00Z', origin)).toBe(0);
  });

  it('formats clocks', () => {
    expect(formatClock(0)).toBe('0:00');
    expect(formatClock(65.7)).toBe('1:05');
    expect(formatClock(3725)).toBe('1:02:05');
    expect(formatClock(null)).toBe('');
    expect(formatClock(Number.NaN)).toBe('');
  });
});
