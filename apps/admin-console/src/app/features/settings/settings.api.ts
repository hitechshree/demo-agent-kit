import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import { environment } from '../../../environments/environment';
import { TenantSettings, TenantSettingsRequest } from '../../core/api/api.models';

/** GET/PUT /v1/settings/tenant (admin+, ADR 0033). */
@Injectable({ providedIn: 'root' })
export class SettingsApi {
  private readonly http = inject(HttpClient);
  private readonly url = `${environment.apiBase}/settings/tenant`;

  get(): Observable<TenantSettings> {
    return this.http.get<TenantSettings>(this.url);
  }

  update(body: TenantSettingsRequest): Observable<TenantSettings> {
    return this.http.put<TenantSettings>(this.url, body);
  }
}
