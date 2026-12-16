import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import { environment } from '../../../environments/environment';
import { KnowledgeSource, KnowledgeSourceRequest } from '../../core/api/api.models';

/** CRUD /v1/knowledge-sources and re-ingest (03-api.md section 4.3). */
@Injectable({ providedIn: 'root' })
export class KnowledgeApi {
  private readonly http = inject(HttpClient);
  private readonly base = `${environment.apiBase}/knowledge-sources`;

  list(): Observable<KnowledgeSource[]> {
    return this.http.get<KnowledgeSource[]>(this.base);
  }

  create(body: KnowledgeSourceRequest): Observable<KnowledgeSource> {
    return this.http.post<KnowledgeSource>(this.base, body);
  }

  ingest(id: string): Observable<KnowledgeSource> {
    return this.http.post<KnowledgeSource>(`${this.base}/${encodeURIComponent(id)}/ingest`, null);
  }

  remove(id: string): Observable<unknown> {
    return this.http.delete(`${this.base}/${encodeURIComponent(id)}`);
  }
}
