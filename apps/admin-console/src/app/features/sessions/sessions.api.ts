import { HttpClient, HttpParams } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import { environment } from '../../../environments/environment';
import {
  SessionDetail,
  SessionEventPage,
  SessionFilter,
  SessionPage,
  SessionSummary,
} from '../../core/api/api.models';

/** Session reads (03-api.md section 4.1). */
@Injectable({ providedIn: 'root' })
export class SessionsApi {
  private readonly http = inject(HttpClient);
  private readonly base = `${environment.apiBase}/sessions`;

  list(filter: SessionFilter, cursor: string | null, limit = 50): Observable<SessionPage> {
    let params = new HttpParams().set('limit', limit);
    for (const [key, value] of Object.entries(filter)) {
      if (typeof value === 'string' && value.trim() !== '') params = params.set(key, value.trim());
    }
    if (cursor) params = params.set('cursor', cursor);
    return this.http.get<SessionPage>(this.base, { params });
  }

  get(id: string): Observable<SessionDetail> {
    return this.http.get<SessionDetail>(`${this.base}/${encodeURIComponent(id)}`);
  }

  events(id: string, after: string | null, limit = 500): Observable<SessionEventPage> {
    let params = new HttpParams().set('limit', limit);
    if (after) params = params.set('after', after);
    return this.http.get<SessionEventPage>(`${this.base}/${encodeURIComponent(id)}/events`, { params });
  }

  live(): Observable<SessionSummary[]> {
    return this.http.get<SessionSummary[]>(`${this.base}/live`);
  }

  end(id: string, reason = 'admin_ended'): Observable<unknown> {
    return this.http.post(`${this.base}/${encodeURIComponent(id)}/end`, { reason });
  }
}
