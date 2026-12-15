import { DestroyRef, Injectable, inject, signal } from '@angular/core';
import { OidcSecurityService } from 'angular-auth-oidc-client';
import { firstValueFrom } from 'rxjs';
import { environment } from '../../../environments/environment';
import { SessionSummary } from '../../core/api/api.models';
import { Problem, toProblem } from '../../core/api/problem';
import { SseParser } from '../../core/api/sse';
import { SessionsApi } from '../sessions/sessions.api';

export const RECONNECT_DELAY_MS = 5000;
export const CLOCK_TICK_MS = 1000;

/** Live sessions: initial GET /v1/sessions/live, then the `live` SSE stream (03-api.md 4.1), reconnecting on loss. */
@Injectable()
export class LiveStore {
  private readonly api = inject(SessionsApi);
  private readonly oidc = inject(OidcSecurityService);

  readonly sessions = signal<SessionSummary[]>([]);
  readonly streaming = signal(false);
  readonly error = signal<Problem | null>(null);
  readonly now = signal(Date.now());

  private abort: AbortController | null = null;
  private reconnect: ReturnType<typeof setTimeout> | null = null;
  private clock: ReturnType<typeof setInterval> | null = null;
  private stopped = false;

  constructor() {
    inject(DestroyRef).onDestroy(() => this.stop());
  }

  start(): void {
    this.stopped = false;
    this.clock = setInterval(() => this.now.set(Date.now()), CLOCK_TICK_MS);
    this.api.live().subscribe({
      next: (rows) => this.sessions.set(rows),
      error: (e: unknown) => this.error.set(toProblem(e)),
    });
    void this.stream();
  }

  stop(): void {
    this.stopped = true;
    this.abort?.abort();
    if (this.reconnect !== null) clearTimeout(this.reconnect);
    if (this.clock !== null) clearInterval(this.clock);
    this.reconnect = null;
    this.clock = null;
  }

  /** Reads the stream until it ends or fails, then schedules a reconnect. */
  async stream(): Promise<void> {
    this.abort = new AbortController();
    try {
      const token = await firstValueFrom(this.oidc.getAccessToken());
      const response = await fetch(`${environment.apiBase}/sessions/live/stream`, {
        headers: { Accept: 'text/event-stream', Authorization: `Bearer ${token}` },
        signal: this.abort.signal,
      });
      if (!response.ok || response.body === null) throw new Error(`Live stream failed (${response.status})`);
      this.streaming.set(true);
      await this.read(response.body);
    } catch (e: unknown) {
      if (!this.stopped) this.error.set(toProblem(e));
    } finally {
      this.streaming.set(false);
      if (!this.stopped) this.reconnect = setTimeout(() => void this.stream(), RECONNECT_DELAY_MS);
    }
  }

  private async read(body: ReadableStream<Uint8Array>): Promise<void> {
    const reader = body.getReader();
    const decoder = new TextDecoder();
    const parser = new SseParser();
    for (;;) {
      const { done, value } = await reader.read();
      if (done) return;
      for (const message of parser.push(decoder.decode(value, { stream: true }))) {
        if (message.event !== 'live') continue;
        const rows: unknown = JSON.parse(message.data);
        if (Array.isArray(rows)) {
          this.sessions.set(rows as SessionSummary[]);
          this.error.set(null);
        }
      }
    }
  }
}
