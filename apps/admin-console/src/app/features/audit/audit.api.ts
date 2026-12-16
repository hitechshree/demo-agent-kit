import { HttpClient, HttpParams } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import { environment } from '../../../environments/environment';
import { AuditFilter, AuditPage } from '../../core/api/api.models';

/** GET /v1/audit-log (admin+, ADR 0033): newest first, cursor paging. */
@Injectable({ providedIn: 'root' })
export class AuditApi {
  private readonly http = inject(HttpClient);
  private readonly base = `${environment.apiBase}/audit-log`;

  list(filter: AuditFilter, cursor: string | null, limit = 50): Observable<AuditPage> {
    let params = new HttpParams().set('limit', limit);
    for (const [key, value] of Object.entries(filter)) {
      if (typeof value === 'string' && value.trim() !== '') params = params.set(key, value.trim());
    }
    if (cursor) params = params.set('cursor', cursor);
    return this.http.get<AuditPage>(this.base, { params });
  }
}
