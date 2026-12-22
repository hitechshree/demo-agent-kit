import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import { environment } from '../../../environments/environment';

/** GET /v1/usage/current (03-api.md 4.5, ADR 0027). Null timestamps are omitted by the API. */
export interface UsageCurrent {
  month: string;
  plan: string;
  minutes_used: number;
  allowance: number;
  pct: number;
  alert_level: 'none' | 'warning' | 'reached';
  hard_stop: boolean;
  blocked: boolean;
  sessions: number;
  cost_usd: number;
  alert_80_sent_at?: string | null;
  alert_100_sent_at?: string | null;
}

/** Usage endpoints of Core.Api (ADR 0027): current month, hard-stop setting (owner) and the monthly CSV export (admin+). */
@Injectable({ providedIn: 'root' })
export class UsageApi {
  private readonly http = inject(HttpClient);
  private readonly base = `${environment.apiBase}/usage`;

  current(): Observable<UsageCurrent> {
    return this.http.get<UsageCurrent>(`${this.base}/current`);
  }

  /** PUT /v1/usage/settings; answers the updated current month. */
  setHardStop(hardStop: boolean): Observable<UsageCurrent> {
    return this.http.put<UsageCurrent>(`${this.base}/settings`, { hard_stop: hardStop });
  }

  /** GET /v1/usage/export?month=YYYY-MM as a CSV blob. */
  exportCsv(month: string): Observable<Blob> {
    return this.http.get(`${this.base}/export`, { params: { month }, responseType: 'blob' });
  }
}
