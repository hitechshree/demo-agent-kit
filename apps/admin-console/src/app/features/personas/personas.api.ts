import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import { environment } from '../../../environments/environment';
import { Persona, PersonaRequest } from '../../core/api/api.models';

/** CRUD /v1/personas (03-api.md section 4.3). */
@Injectable({ providedIn: 'root' })
export class PersonasApi {
  private readonly http = inject(HttpClient);
  private readonly base = `${environment.apiBase}/personas`;

  list(): Observable<Persona[]> {
    return this.http.get<Persona[]>(this.base);
  }

  create(body: PersonaRequest): Observable<Persona> {
    return this.http.post<Persona>(this.base, body);
  }

  update(id: string, body: PersonaRequest): Observable<Persona> {
    return this.http.put<Persona>(`${this.base}/${encodeURIComponent(id)}`, body);
  }
}
