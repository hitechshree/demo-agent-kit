import { HttpClient, HttpParams } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import { environment } from '../../../environments/environment';
import { CreatedLink, LinkRequest, LinkSummary } from '../../core/api/api.models';

/** Personal demo links (03-api.md 4.3): list, create one, bulk CSV. Editor+. */
@Injectable({ providedIn: 'root' })
export class LinksApi {
  private readonly http = inject(HttpClient);
  private readonly base = `${environment.apiBase}/links`;

  list(appId: string | null): Observable<LinkSummary[]> {
    const params = appId ? new HttpParams().set('app_id', appId) : new HttpParams();
    return this.http.get<LinkSummary[]>(this.base, { params });
  }

  create(body: LinkRequest): Observable<CreatedLink> {
    return this.http.post<CreatedLink>(this.base, body);
  }

  /** Uploads a CSV (columns name, email, company, role, reason_contacted) and returns the CSV with one URL per row. */
  bulk(file: Blob, appId: string, expiresInDays: number, maxUses: number): Observable<Blob> {
    const form = new FormData();
    form.append('file', file, 'links.csv');
    form.append('app_id', appId);
    form.append('expires_in_days', String(expiresInDays));
    form.append('max_uses', String(maxUses));
    return this.http.post(`${this.base}/bulk`, form, { responseType: 'blob' });
  }
}
