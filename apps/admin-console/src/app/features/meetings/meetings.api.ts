import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable, map } from 'rxjs';
import { environment } from '../../../environments/environment';
import {
  BotList,
  CalendarConnection,
  CalendarProvider,
  CalendarSyncResult,
  CreateBotRequest,
  CreateBotResponse,
  EntrySettings,
  EntrySettingsRequest,
  MeetingBot,
} from './meetings.models';

/** Meetings service: bots (ADR 0024), settings and calendar connections (ADR 0034). */
@Injectable({ providedIn: 'root' })
export class MeetingsApi {
  private readonly http = inject(HttpClient);
  private readonly base = `${environment.apiBase}/meetings`;

  bots(limit = 100): Observable<MeetingBot[]> {
    return this.http.get<BotList>(`${this.base}/bots`, { params: { limit } }).pipe(map((list) => list.items));
  }

  createBot(body: CreateBotRequest): Observable<CreateBotResponse> {
    return this.http.post<CreateBotResponse>(`${this.base}/bots`, body);
  }

  bot(id: string): Observable<MeetingBot> {
    return this.http.get<MeetingBot>(`${this.base}/bots/${encodeURIComponent(id)}`);
  }

  command(id: string, command: 'leave' | 'pause' | 'resume'): Observable<unknown> {
    return this.http.post(`${this.base}/bots/${encodeURIComponent(id)}/${command}`, null);
  }

  settings(): Observable<EntrySettings> {
    return this.http.get<EntrySettings>(`${this.base}/settings`);
  }

  saveSettings(body: EntrySettingsRequest): Observable<EntrySettings> {
    return this.http.put<EntrySettings>(`${this.base}/settings`, body);
  }

  authorizeCalendar(provider: CalendarProvider): Observable<string> {
    return this.http
      .post<{ authorization_url: string }>(`${this.base}/calendar/authorize`, { provider })
      .pipe(map((r) => r.authorization_url));
  }

  connectCalendar(code: string, state: string): Observable<CalendarConnection> {
    return this.http.post<CalendarConnection>(`${this.base}/calendar/connections`, { code, state });
  }

  calendars(): Observable<CalendarConnection[]> {
    return this.http.get<CalendarConnection[]>(`${this.base}/calendar/connections`);
  }

  updateCalendar(id: string, body: { auto_join_rule: string | null; app_id: string | null }): Observable<CalendarConnection> {
    return this.http.patch<CalendarConnection>(`${this.base}/calendar/connections/${encodeURIComponent(id)}`, body);
  }

  removeCalendar(id: string): Observable<unknown> {
    return this.http.delete(`${this.base}/calendar/connections/${encodeURIComponent(id)}`);
  }

  syncCalendar(id: string): Observable<CalendarSyncResult> {
    return this.http.post<CalendarSyncResult>(`${this.base}/calendar/connections/${encodeURIComponent(id)}/sync`, null);
  }
}
