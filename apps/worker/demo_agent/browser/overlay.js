// Visible cursor, click ripple and highlight box for buyers (04-worker.md section 7). Injected with
// context.add_init_script. Lives in a shadow root, pointer-events: none, never changes page layout.
// Also tracks the last DOM mutation time for the settle logic in waits.py.
(() => {
  if (window.__demoAgentOverlay) return;
  let lastMutation = performance.now();
  const startObserver = () => {
    new MutationObserver((records) => {
      if (records.some((r) => !(r.target instanceof Element && r.target.closest && r.target.closest('#__demo_agent_overlay')))) {
        lastMutation = performance.now();
      }
    }).observe(document.documentElement, { subtree: true, childList: true, attributes: true, characterData: true });
  };
  let root = null;
  let cursor = null;
  let pos = { x: -40, y: -40 };
  const ACCENT = '#2563eb';

  function ensureRoot() {
    if (root && root.isConnected) return root;
    const host = document.createElement('div');
    host.id = '__demo_agent_overlay';
    host.style.cssText = 'position:fixed;inset:0;pointer-events:none;z-index:2147483647;';
    root = host.attachShadow({ mode: 'closed' });
    root.innerHTML = '<style>.c{position:fixed;width:24px;height:24px;left:0;top:0;transform:translate(-40px,-40px);}' +
      '.r{position:fixed;border:2px solid ' + ACCENT + ';border-radius:50%;width:0;height:0;opacity:.8;' +
      'transition:all 300ms ease-out}.h{position:fixed;border:2px solid ' + ACCENT + ';border-radius:6px;transition:opacity 300ms}' +
      '.l{position:absolute;top:-26px;left:0;background:' + ACCENT + ';color:#fff;font:12px system-ui;padding:3px 8px;' +
      'border-radius:10px;white-space:nowrap}</style>' +
      '<svg class="c" viewBox="0 0 24 24"><path d="M3 2l7 19 2.5-7.5L20 11z" fill="#111" stroke="#fff" stroke-width="1.5"/></svg>';
    cursor = root.querySelector('.c');
    (document.body || document.documentElement).appendChild(host);
    return root;
  }

  const ease = (t) => (t < 0.5 ? 4 * t * t * t : 1 - Math.pow(-2 * t + 2, 3) / 2);

  function moveCursor(x, y, ms) {
    ensureRoot();
    const from = { ...pos };
    const start = performance.now();
    return new Promise((resolve) => {
      function frame(now) {
        const t = Math.min(1, (now - start) / Math.max(1, ms));
        const k = ease(t);
        pos = { x: from.x + (x - from.x) * k, y: from.y + (y - from.y) * k };
        cursor.style.transform = 'translate(' + pos.x + 'px,' + pos.y + 'px)';
        if (t < 1) requestAnimationFrame(frame); else resolve(true);
      }
      requestAnimationFrame(frame);
    });
  }

  function ripple(x, y) {
    const r = ensureRoot();
    const el = document.createElement('div');
    el.className = 'r';
    el.style.left = x + 'px';
    el.style.top = y + 'px';
    r.appendChild(el);
    requestAnimationFrame(() => {
      el.style.width = '32px'; el.style.height = '32px'; el.style.left = (x - 16) + 'px'; el.style.top = (y - 16) + 'px';
      el.style.opacity = '0';
    });
    setTimeout(() => el.remove(), 350);
  }

  function highlight(bbox, label, seconds, fontPx) {
    const r = ensureRoot();
    const el = document.createElement('div');
    el.className = 'h';
    el.style.left = (bbox[0] - 4) + 'px'; el.style.top = (bbox[1] - 4) + 'px';
    el.style.width = (bbox[2] + 8) + 'px'; el.style.height = (bbox[3] + 8) + 'px';
    if (label) {
      const pill = document.createElement('div');
      pill.className = 'l';
      pill.textContent = label;
      if (fontPx) { pill.style.fontSize = fontPx + 'px'; pill.style.top = -(fontPx + 14) + 'px'; } // meetings: 12.6
      el.appendChild(pill);
    }
    r.appendChild(el);
    setTimeout(() => { el.style.opacity = '0'; setTimeout(() => el.remove(), 300); }, seconds * 1000);
  }

  window.__demoAgentOverlay = {
    moveCursor, ripple, highlight,
    quietForMs: () => performance.now() - lastMutation,
  };
  if (document.documentElement) startObserver(); else document.addEventListener('DOMContentLoaded', startObserver);
})();
