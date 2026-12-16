// Writes the audio Chromium plays as the fake microphone (--use-file-for-fake-audio-capture): a voiced,
// syllable-like tone, so the E2E "talks" to the widget without a real microphone or committed binary files.
import { writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

export const SAMPLE_RATE = 16_000;

/** 16-bit mono PCM WAV bytes: 180 Hz voice-like tone, amplitude varying like syllables (never silent). */
export function speechWav(seconds: number): Uint8Array {
  const samples = Math.floor(seconds * SAMPLE_RATE);
  const buffer = Buffer.alloc(44 + samples * 2);
  buffer.write('RIFF', 0);
  buffer.writeUInt32LE(36 + samples * 2, 4);
  buffer.write('WAVEfmt ', 8);
  buffer.writeUInt32LE(16, 16);
  buffer.writeUInt16LE(1, 20); // PCM
  buffer.writeUInt16LE(1, 22); // mono
  buffer.writeUInt32LE(SAMPLE_RATE, 24);
  buffer.writeUInt32LE(SAMPLE_RATE * 2, 28);
  buffer.writeUInt16LE(2, 32);
  buffer.writeUInt16LE(16, 34);
  buffer.write('data', 36);
  buffer.writeUInt32LE(samples * 2, 40);
  for (let i = 0; i < samples; i++) {
    const t = i / SAMPLE_RATE;
    const envelope = 0.6 + 0.4 * Math.sin(2 * Math.PI * 4 * t);
    const voice = Math.sin(2 * Math.PI * 180 * t) + 0.5 * Math.sin(2 * Math.PI * 360 * t);
    buffer.writeInt16LE(Math.round(9000 * envelope * voice), 44 + i * 2);
  }
  return buffer;
}

export function writeSpeechWav(): string {
  const path = join(tmpdir(), 'demo-agent-widget-e2e-speech.wav');
  writeFileSync(path, speechWav(4));
  return path;
}
