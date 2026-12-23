import { DestroyRef, Injectable, inject, signal } from '@angular/core';
import { OidcSecurityService } from 'angular-auth-oidc-client';
import { firstValueFrom } from 'rxjs';
import { environment } from '../../../environments/environment';
import { SessionSummary } from '../../core/api/api.models';
import { Problem, toProblem } from '../../core/api/problem';
import { SseParser } from '../../core/api/sse';
import { AuthService } from '../../core/auth/auth.service';
import { SessionsApi } from '../sessions/sessions.api';

/** First reconnect delay; doubles after each failed attempt up to MAX_RECONNECT_DELAY_MS, resets once connected. */
export const RECONNECT_DELAY_MS = 5000;
export const MAX_RECONNECT_DELAY_MS = 60_000;
export const CLOCK_TICK_MS = 1000;

/** The stream endpoint answered with an HTTP error status. */
class StreamHttpError extends Error {
  constructor(readonly status: number) {
    super(`Live stream failed (${status})`);
  }
}

/**
 * Live sessions: initial GET /v1/sessions/live, then the `live` SSE stream (03-api.md 4.1), reconnecting on loss with
 * capped exponential backoff. A 401 gets one silent token refresh; if that fails the session is over (sign-in page).
 * A 403 stops reconnecting.
 */
@Injectable()
export class LiveStore {
  private readonly api = inject(SessionsApi);
  private readonly oidc = inject(OidcSecurityService);
  private readonly auth = inject(AuthService);

  readonly sessions = signal<SessionSummary[]>([]);
  readonly streaming = signal(false);
  readonly error = signal<Problem | null>(null);
  readonly now = signal(Date.now());

  private abort: AbortController | null = null;
  private reconnect: ReturnType<typeof setTimeout> | null = null;
  private clock: ReturnType<typeof setInterval> | null = null;
  private stopped = false;
  private failures = 0;

  constructor() {
    inject(DestroyRef).onDestroy(() => this.stop());
  }

  start(): void {
    this.stopped = false;
    this.failures = 0;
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

  /** Reads the stream until it ends or fails, then reconnects (or gives up on 401/403). */
  async stream(): Promise<void> {
    this.abort = new AbortController();
    let status: number | null = null;
    try {
      const token = await firstValueFrom(this.oidc.getAccessToken());
      const response = await fetch(`${environment.apiBase}/sessions/live/stream`, {
        headers: { Accept: 'text/event-stream', Authorization: `Bearer ${token}` },
        signal: this.abort.signal,
      });
      if (!response.ok || response.body === null) throw new StreamHttpError(response.status);
      this.failures = 0;
      this.streaming.set(true);
      await this.read(response.body);
    } catch (e: unknown) {
      if (e instanceof StreamHttpError) status = e.status;
      if (!this.stopped) this.error.set(toProblem(e));
    } finally {
      this.streaming.set(false);
    }
    await this.afterDisconnect(status);
  }

  private async afterDisconnect(status: number | null): Promise<void> {
    if (this.stopped || status === 403) return;
    if (status === 401) {
      const refreshed = await firstValueFrom(this.auth.refreshSession());
      if (this.stopped) return;
      if (!refreshed) {
        this.stop();
        this.auth.sessionExpired();
        return;
      }
    }
    const delay = Math.min(RECONNECT_DELAY_MS * 2 ** this.failures, MAX_RECONNECT_DELAY_MS);
    this.failures += 1;
    this.reconnect = setTimeout(() => void this.stream(), delay);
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
