import { HttpClient, HttpParams } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import { environment } from '../../../environments/environment';
import { Lead, LeadFilter } from '../../core/api/api.models';

/** GET /v1/leads (03-api.md 4.5): visitors with their latest brief. */
@Injectable({ providedIn: 'root' })
export class LeadsApi {
  private readonly http = inject(HttpClient);

  list(filter: LeadFilter): Observable<Lead[]> {
    let params = new HttpParams();
    for (const [key, value] of Object.entries(filter)) {
      if (typeof value === 'string' && value.trim() !== '') params = params.set(key, value.trim());
    }
    return this.http.get<Lead[]>(`${environment.apiBase}/leads`, { params });
  }
}
