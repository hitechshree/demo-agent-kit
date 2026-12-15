// Tiny HTML helpers. Every dynamic value goes through esc().

export function esc(value: string | number): string {
  return String(value)
    .replaceAll('&', '&amp;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
    .replaceAll('"', '&quot;')
    .replaceAll("'", '&#39;');
}

export interface LayoutOptions {
  readonly title: string;
  readonly body: string;
  readonly nav?: boolean;
  readonly tsOverlay?: boolean;
}

const NAV = `<nav aria-label="Main" data-testid="nav">
  <a href="/" data-testid="nav-dashboard">Dashboard</a>
  <a href="/customers" data-testid="nav-customers">Customers</a>
  <a href="/invoices" data-testid="nav-invoices">Invoices</a>
  <a href="/reports" data-testid="nav-reports">Reports</a>
  <a href="/settings" data-testid="nav-settings">Settings</a>
</nav>`;

const STYLE = `body{font-family:system-ui,sans-serif;margin:0;color:#1d2433}
nav{display:flex;gap:16px;padding:12px 24px;background:#1f3a5f}nav a{color:#fff}
main{padding:24px}table{border-collapse:collapse}td,th{border:1px solid #ccd;padding:6px 10px}
.kpis{display:flex;gap:16px}.kpi{border:1px solid #ccd;padding:16px;min-width:160px}
[role=tab][aria-selected=true]{font-weight:700;border-bottom:3px solid #1f3a5f}
dialog{border:1px solid #888;padding:24px}.hint{color:#f7f7f7;font-size:9px}
#ts-overlay{position:fixed;top:0;right:0;background:#000;color:#0f0;font:28px monospace;padding:4px 8px;z-index:9999}`;

// Dev flag for the screen-streaming spike: a millisecond clock to measure glass-to-glass delay.
const TS_OVERLAY = `<div id="ts-overlay" data-testid="ts-overlay"></div>
<script>(function t(){document.getElementById('ts-overlay').textContent=String(Date.now());requestAnimationFrame(t)})()</script>`;

export function layout(opts: LayoutOptions): string {
  return `<!doctype html>
<html lang="en"><head><meta charset="utf-8"><title>${esc(opts.title)}</title>
<meta name="viewport" content="width=device-width, initial-scale=1"><style>${STYLE}</style></head>
<body>${opts.nav === false ? '' : NAV}<main data-testid="main">${opts.body}</main>${opts.tsOverlay ? TS_OVERLAY : ''}</body></html>`;
}

/** Accessible tab list; tabs switch panels client-side (role=tab, aria-selected). */
export function tabs(label: string, names: readonly string[], panels: readonly string[]): string {
  const ids = names.map((n) => n.toLowerCase().replaceAll(' ', '-'));
  const tabButtons = names
    .map(
      (n, i) =>
        `<button role="tab" id="tab-${ids[i]}" aria-controls="panel-${ids[i]}" aria-selected="${i === 0}" data-testid="tab-${ids[i]}">${esc(n)}</button>`,
    )
    .join('');
  const panelDivs = panels
    .map(
      (p, i) =>
        `<div role="tabpanel" id="panel-${ids[i]}" aria-labelledby="tab-${ids[i]}" data-testid="panel-${ids[i]}"${i === 0 ? '' : ' hidden'}>${p}</div>`,
    )
    .join('');
  return `<div role="tablist" aria-label="${esc(label)}" data-testid="tablist">${tabButtons}</div>${panelDivs}
<script>document.querySelectorAll('[role=tab]').forEach(function(t){t.addEventListener('click',function(){
document.querySelectorAll('[role=tab]').forEach(function(o){o.setAttribute('aria-selected',String(o===t));
document.getElementById(o.getAttribute('aria-controls')).hidden=o!==t;});});});</script>`;
}
