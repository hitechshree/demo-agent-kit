import { HttpClient, HttpHeaders, HttpResponse } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable, map } from 'rxjs';
import { environment } from '../../../environments/environment';
import {
  AppRequest,
  CredentialsRequest,
  ForbiddenRule,
  ForbiddenRuleRequest,
  JsonObject,
  MapRequest,
  MapSummary,
  OnboardingStatus,
  ProductMap,
  TargetApp,
  VersionedMap,
} from '../../core/api/api.models';

/** POST .../maps/import response (ADR 0021): the new draft and what the import did. */
export interface MapImportResult {
  map: ProductMap;
  report: Record<string, number>;
}

function versioned(response: HttpResponse<ProductMap>): VersionedMap {
  if (response.body === null) throw new Error('Empty map response');
  return { map: response.body, etag: response.headers.get('ETag') };
}

/** Target apps and product map versions (03-api.md section 4.2). */
@Injectable({ providedIn: 'root' })
export class AppsApi {
  private readonly http = inject(HttpClient);
  private readonly base = `${environment.apiBase}/apps`;

  list(): Observable<TargetApp[]> {
    return this.http.get<TargetApp[]>(this.base);
  }

  get(appId: string): Observable<TargetApp> {
    return this.http.get<TargetApp>(`${this.base}/${encodeURIComponent(appId)}`);
  }

  create(body: AppRequest): Observable<TargetApp> {
    return this.http.post<TargetApp>(this.base, body);
  }

  /** Stores the demo account in the secret store (admin); the API answers 204 and never echoes it. */
  setCredentials(appId: string, body: CredentialsRequest): Observable<unknown> {
    return this.http.put(`${this.base}/${encodeURIComponent(appId)}/credentials`, body);
  }

  onboarding(appId: string): Observable<OnboardingStatus> {
    return this.http.get<OnboardingStatus>(`${this.base}/${encodeURIComponent(appId)}/onboarding`);
  }

  /** Imports a map document (docs/runbooks/product-map-format.md) as the next draft version. */
  importMap(appId: string, document: JsonObject): Observable<MapImportResult> {
    return this.http.post<MapImportResult>(`${this.mapsUrl(appId)}/import`, document);
  }

  /** Adds a forbidden rule (admin+); it applies to the app at once, independent of map versions. */
  addRule(appId: string, body: ForbiddenRuleRequest): Observable<ForbiddenRule> {
    return this.http.post<ForbiddenRule>(`${this.base}/${encodeURIComponent(appId)}/forbidden-rules`, body);
  }

  maps(appId: string): Observable<MapSummary[]> {
    return this.http.get<MapSummary[]>(this.mapsUrl(appId));
  }

  map(appId: string, version: number): Observable<VersionedMap> {
    return this.http
      .get<ProductMap>(`${this.mapsUrl(appId)}/${version}`, { observe: 'response' })
      .pipe(map(versioned));
  }

  /** Replaces a draft (`etag` = If-Match) or, with `etag` null, creates draft `version` (If-None-Match: *). */
  saveDraft(appId: string, version: number, body: MapRequest, etag: string | null): Observable<VersionedMap> {
    const headers = etag === null ? new HttpHeaders({ 'If-None-Match': '*' }) : new HttpHeaders({ 'If-Match': etag });
    return this.http
      .put<ProductMap>(`${this.mapsUrl(appId)}/${version}`, body, { headers, observe: 'response' })
      .pipe(map(versioned));
  }

  publish(appId: string, version: number): Observable<VersionedMap> {
    return this.http
      .post<ProductMap>(`${this.mapsUrl(appId)}/${version}/publish`, null, { observe: 'response' })
      .pipe(map(versioned));
  }

  private mapsUrl(appId: string): string {
    return `${this.base}/${encodeURIComponent(appId)}/maps`;
  }
}
