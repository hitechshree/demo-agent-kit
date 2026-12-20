import { type Page, type Route } from '@playwright/test';

/** In-memory Core.Api for E2E: just the routes the console calls, with the response shapes of the C# endpoints. */

const APP_ID = '0193c6a1-0000-7000-8000-00000000a001';
const SESSION_ID = '0193c6f2-0000-7000-8000-00000000b001';
const T0 = Date.parse('2026-12-01T10:00:00Z');
const at = (s: number) => new Date(T0 + s * 1000).toISOString();

const page = (key: string, title: string, key_elements: { role: string; name: string }[] = []) => ({
  page_key: key,
  url_pattern: `/${key.replaceAll('.', '/')}`,
  title,
  purpose: `${title} screen`,
  reach_steps: [],
  key_elements,
  screenshot_ref: null,
});

interface StoredMap {
  id: string;
  app_id: string;
  version: number;
  status: string;
  source: string;
  notes: string | null;
  created_at: string;
  published_at: string | null;
  pages: unknown[];
  features: { page_keys: string[] }[];
  forbidden_rules: unknown[];
}

interface Rule {
  id: string;
  kind: string;
  pattern: Record<string, unknown>;
  reason: string;
  enabled: boolean;
}

export const IDS = { APP_ID, SESSION_ID };

export class ApiFake {
  /** GET /v1/usage/current; tests may replace it. `hard_stop` follows PUT /v1/usage/settings. */
  usage = {
    month: '2026-12',
    plan: 'starter',
    minutes_used: 250,
    allowance: 300,
    pct: 83,
    alert_level: 'warning',
    hard_stop: false,
    blocked: false,
    sessions: 9,
    cost_usd: 1.5,
    alert_80_sent_at: at(3600),
  };
  readonly calls: { method: string; path: string; authorization: string | null; headers: Record<string, string>; body: unknown }[] = [];
  readonly maps: StoredMap[] = [
    {
      id: 'map-1',
      app_id: APP_ID,
      version: 1,
      status: 'published',
      source: 'import',
      notes: 'initial',
      created_at: at(0),
      published_at: at(0),
      pages: [page('home', 'Home', [{ role: 'button', name: 'Delete account' }, { role: 'link', name: 'Reports' }]), page('reports.sales', 'Sales report')],
      features: [],
      forbidden_rules: [],
    },
  ];

  /** App-level state the onboarding checklist is derived from. */
  credentialsSet = false;
  readonly rules: Rule[] = [];
  readonly imports: unknown[] = [];

  private readonly session = {
    id: SESSION_ID,
    app_id: APP_ID,
    channel: 'widget',
    status: 'ended',
    language: 'en',
    requested_at: at(0),
    started_at: at(0),
    ended_at: at(300),
    end_reason: 'visitor_left',
    duration_s: 300,
    lead_score: 'hot',
    visitor: { id: 'v1', name: 'Priya Sharma', email: 'p***@acme.com', company: 'Acme' },
  };

  constructor(private readonly accessToken: string) {}

  async install(page: Page): Promise<void> {
    await page.route('**/v1/**', (route) => this.handle(route));
  }

  private async handle(route: Route): Promise<void> {
    const request = route.request();
    const url = new URL(request.url());
    const method = request.method();
    const authorization = request.headers()['authorization'] ?? null;
    let body: unknown;
    try {
      body = request.postDataJSON();
    } catch {
      body = request.postData();
    }
    this.calls.push({ method, path: url.pathname + url.search, authorization, headers: request.headers(), body });
    if (authorization !== `Bearer ${this.accessToken}`) {
      return this.problem(route, 401, 'unauthorized', 'Unauthorized');
    }
    const path = url.pathname.replace(/^\/v1/, '');
    const maps = /^\/apps\/([^/]+)\/maps(?:\/(\d+))?(\/publish)?$/.exec(path);

    if (method === 'GET' && path === '/sessions') return this.ok(route, { items: [this.session], next_cursor: null });
    if (method === 'GET' && path === '/sessions/live') return this.ok(route, []);
    if (method === 'GET' && path === `/sessions/${SESSION_ID}`) {
      return this.ok(route, {
        session: this.session,
        brief: {
          summary: 'Wants weekly sales reports for 40 reps.',
          lead_score: 'hot',
          lead_score_reasons: ['Budget confirmed'],
          next_step: 'Book a technical call',
          buyer: { name: 'Priya Sharma', email_masked: 'p***@acme.com', company: 'Acme', role: 'VP Sales' },
          questions: ['Can reports be scheduled?'],
        },
        links: { recording: null, transcript: null, action_log: null },
      });
    }
    if (method === 'GET' && path === `/sessions/${SESSION_ID}/events`) return this.ok(route, { items: this.events(), next_after: null });
    if (method === 'GET' && path === '/apps') return this.ok(route, [this.app()]);
    if (method === 'GET' && path === `/apps/${APP_ID}`) return this.ok(route, this.app());
    if (method === 'GET' && path === `/apps/${APP_ID}/onboarding`) return this.ok(route, this.onboarding());
    if (method === 'PUT' && path === `/apps/${APP_ID}/credentials`) {
      this.credentialsSet = true;
      return route.fulfill({ status: 204 });
    }
    if (method === 'POST' && path === `/apps/${APP_ID}/maps/import`) return this.importMap(route, body);
    if (method === 'POST' && path === `/apps/${APP_ID}/forbidden-rules`) {
      const rule = { ...(body as Omit<Rule, 'id' | 'enabled'>), id: `rule-${this.rules.length + 1}`, enabled: true };
      this.rules.push(rule);
      return this.ok(route, rule, undefined, 201);
    }
    if (maps) return this.handleMaps(route, method, maps[2], maps[3], body, request.headers());
    if (method === 'GET' && path === '/personas') return this.ok(route, []);
    if (path.startsWith('/usage/')) return this.handleUsage(route, method, path, url.searchParams.get('month'), body);
    if (method === 'GET' && path === '/knowledge-sources') return this.ok(route, []);
    return this.problem(route, 404, 'not_found', 'Not found');
  }

  private handleMaps(
    route: Route,
    method: string,
    version: string | undefined,
    publish: string | undefined,
    body: unknown,
    headers: Record<string, string>,
  ): Promise<void> {
    if (version === undefined) {
      const summaries = this.maps.map((m) => ({ id: m.id, version: m.version, status: m.status, source: m.source, notes: m.notes, created_at: m.created_at, published_at: m.published_at }));
      return this.ok(route, summaries.sort((a, b) => b.version - a.version));
    }
    const n = Number(version);
    const existing = this.maps.find((m) => m.version === n);
    if (method === 'GET') return existing ? this.ok(route, this.withRules(existing), `"etag-${n}"`) : this.problem(route, 404, 'not_found', 'Map version not found');
    if (method === 'PUT') {
      const content = body as { notes: string | null; pages: unknown[]; features: { page_keys: string[] }[] };
      if (!existing && headers['if-none-match'] === '*') {
        const created: StoredMap = { ...content, id: `map-${n}`, app_id: APP_ID, version: n, status: 'draft', source: 'manual', created_at: at(n), published_at: null, forbidden_rules: [] };
        this.maps.push(created);
        return this.ok(route, this.withRules(created), `"etag-${n}"`, 201);
      }
      if (existing?.status === 'draft' && headers['if-match'] === `"etag-${n}"`) {
        Object.assign(existing, content);
        return this.ok(route, this.withRules(existing), `"etag-${n}"`);
      }
      return this.problem(route, 409, 'conflict', 'The map changed since it was read; reload and retry.');
    }
    if (method === 'POST' && publish && existing?.status === 'draft') {
      for (const m of this.maps) if (m.status === 'published') m.status = 'archived';
      existing.status = 'published';
      existing.published_at = at(999);
      return this.ok(route, this.withRules(existing), `"etag-${n}-p"`);
    }
    return this.problem(route, 409, 'conflict', 'Only a draft map can be published.');
  }

  private handleUsage(route: Route, method: string, path: string, month: string | null, body: unknown): Promise<void> {
    if (method === 'GET' && path === '/usage/current') return this.ok(route, this.usage);
    if (method === 'PUT' && path === '/usage/settings') {
      const hardStop = (body as { hard_stop?: unknown } | null)?.hard_stop;
      if (typeof hardStop !== 'boolean') return this.problem(route, 400, 'validation_failed', 'hard_stop is required');
      this.usage = { ...this.usage, hard_stop: hardStop };
      return this.ok(route, this.usage);
    }
    if (method === 'GET' && path === '/usage/export' && month && /^\d{4}-\d{2}$/.test(month)) {
      const csv =
        'month,session_id,app_id,app_name,channel,status,end_reason,started_at,ended_at,duration_s,billed_minutes,cost_usd\r\n' +
        `${month},${SESSION_ID},${APP_ID},Fixture CRM,widget,completed,visitor_left,${at(0)},${at(300)},300,5,0.1200\r\n`;
      return route.fulfill({
        status: 200,
        contentType: 'text/csv; charset=utf-8',
        headers: { 'Content-Disposition': `attachment; filename=usage-${month}.csv` },
        body: csv,
      });
    }
    return this.problem(route, 400, 'validation_failed', 'Bad usage request');
  }

  private withRules(m: StoredMap): StoredMap {
    return { ...m, forbidden_rules: [...this.rules] };
  }

  private onboarding() {
    const published = this.maps.filter((m) => m.published_at !== null).map((m) => m.published_at ?? '').sort()[0] ?? null;
    const step = (key: string, done: boolean, detail: string) => ({ key, done, done_at: done ? at(60) : null, detail });
    const steps = [
      step('app', true, 'Target app created.'),
      step('credentials', this.credentialsSet, this.credentialsSet ? 'Demo account stored in the secret store.' : 'No demo account stored yet.'),
      step('map', published !== null, published ? 'A product map is published.' : 'No product map published yet.'),
      step('persona', true, '1 persona(s).'),
      step('knowledge', false, '0 of 0 knowledge source(s) ready.'),
      step('widget', false, 'No allowed widget origin and no widget session yet.'),
    ];
    return {
      app_id: APP_ID, started_at: at(0), live_at: published, time_to_live_s: published ? 4 * 3600 : null, elapsed_s: 4 * 3600,
      completed_steps: steps.filter((x) => x.done).length, total_steps: steps.length, steps,
    };
  }

  private importMap(route: Route, body: unknown): Promise<void> {
    const doc = body as { notes?: string | null; pages?: unknown[]; features?: { page_keys: string[] }[] };
    if (!Array.isArray(doc.pages) || doc.pages.length === 0) {
      return route.fulfill({
        status: 400,
        contentType: 'application/problem+json',
        body: JSON.stringify({ type: 'https://errors.demoagent.dev/validation_failed', title: 'Map import is invalid', status: 400, detail: null, errors: { pages: ['At least one page is required.'] } }),
      });
    }
    this.imports.push(body);
    const version = Math.max(...this.maps.map((m) => m.version)) + 1;
    const created: StoredMap = {
      id: `map-${version}`, app_id: APP_ID, version, status: 'draft', source: 'import', notes: doc.notes ?? null,
      created_at: at(version), published_at: null, pages: doc.pages, features: doc.features ?? [], forbidden_rules: [],
    };
    this.maps.push(created);
    return this.ok(route, { map: this.withRules(created), report: { pages: doc.pages.length, features: created.features.length } }, `"etag-${version}"`, 201);
  }

  private app() {
    return {
      id: APP_ID,
      name: 'Fixture CRM',
      base_url: 'http://localhost:4000',
      url_allowlist: ['http://localhost:4000/**'],
      login_method: 'password',
      reset_method: 'none',
      reset_hook_url: null,
      zoom_percent: 100,
      viewport_width: 1280,
      viewport_height: 800,
      status: 'ready',
      has_credentials: true,
      created_at: at(0),
      updated_at: at(0),
    };
  }

  private events() {
    const ev = (id: string, s: number, type: string, actor: string, payload: Record<string, unknown>, turn = 't_0001', latency: number | null = null) => ({
      id,
      turn_id: turn,
      ts: at(s),
      type,
      actor,
      payload,
      latency_ms: latency,
    });
    return [
      ev('e1', 3, 'utterance.final', 'visitor', { text: 'Show me the sales report', speaker_name: 'Priya' }),
      ev('e2', 4, 'tool.call', 'agent', { tool: 'navigate', args: { page_key: 'reports.sales' }, model: 'fake-llm' }),
      ev('e3', 5, 'tool.result', 'system', { tool: 'navigate', ok: true }, 't_0001', 640),
      ev('e4', 6, 'turn.latency', 'system', { total_ms: 980, eos_to_stt_ms: 120, stt_to_llm_first_token_ms: 520, llm_to_tts_first_audio_ms: 340 }),
      ev('e5', 7, 'utterance.final', 'agent', { text: 'Here is the sales report by region.' }),
      ev('e6', 20, 'utterance.final', 'visitor', { text: 'Can I export it?', speaker_name: 'Priya' }, 't_0002'),
      ev('e7', 21, 'tool.call', 'agent', { tool: 'click', args: { element_id: 'e12' }, model: 'fake-llm' }, 't_0002'),
      ev('e8', 22, 'tool.result', 'system', { tool: 'click', ok: false, error_code: 'ELEMENT_NOT_FOUND' }, 't_0002', 300),
      ev('e9', 25, 'qualification.recorded', 'agent', { field: 'team_size', value: 40, confidence: 0.9 }, 't_0002'),
    ];
  }

  private ok(route: Route, body: unknown, etag?: string, status = 200): Promise<void> {
    return route.fulfill({ status, contentType: 'application/json', headers: etag ? { ETag: etag } : {}, body: JSON.stringify(body) });
  }

  private problem(route: Route, status: number, code: string, title: string): Promise<void> {
    return route.fulfill({
      status,
      contentType: 'application/problem+json',
      body: JSON.stringify({ type: `https://errors.demoagent.dev/${code}`, title, status, detail: null, errors: null }),
    });
  }
}
