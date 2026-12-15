// Collects interactive and structural elements for the observation builder (04-worker.md section 4).
// Evaluated with page.evaluate(source, {generation}). Element handles are kept in window.__demoAgentRefs
// (a JS map, not DOM attributes) so the page is not modified; ids are only valid for one generation.
(args) => {
  const KEEP = new Set(['button', 'link', 'textbox', 'searchbox', 'combobox', 'listbox', 'option', 'checkbox', 'radio',
    'switch', 'tab', 'menuitem', 'slider', 'spinbutton', 'table', 'heading', 'dialog', 'alert', 'img']);
  const OVERLAY_ID = '__demo_agent_overlay';
  const clean = (s) => (s || '').replace(/\s+/g, ' ').trim();

  function implicitRole(el) {
    const tag = el.tagName.toLowerCase();
    const type = (el.getAttribute('type') || '').toLowerCase();
    if (tag === 'a') return el.hasAttribute('href') ? 'link' : null;
    if (tag === 'button' || tag === 'summary') return 'button';
    if (tag === 'select') return el.multiple || el.size > 1 ? 'listbox' : 'combobox';
    if (tag === 'textarea') return 'textbox';
    if (tag === 'table') return 'table';
    if (tag === 'dialog') return 'dialog';
    if (/^h[1-3]$/.test(tag)) return 'heading';
    if (tag === 'img') return el.getAttribute('alt') ? 'img' : null;
    if (tag === 'input') {
      if (type === 'hidden') return null;
      if (['button', 'submit', 'reset', 'image', 'file'].includes(type)) return 'button';
      if (type === 'checkbox') return 'checkbox';
      if (type === 'radio') return 'radio';
      if (type === 'range') return 'slider';
      if (type === 'number') return 'spinbutton';
      if (type === 'search') return 'searchbox';
      return 'textbox';
    }
    if (el.isContentEditable && el.getAttribute('contenteditable') !== null) return 'textbox';
    return null;
  }

  function roleOf(el) {
    const explicit = (el.getAttribute('role') || '').trim().split(/\s+/)[0];
    return explicit || implicitRole(el);
  }

  function textWithoutControls(node) {
    let out = '';
    node.childNodes.forEach((c) => {
      if (c.nodeType === Node.TEXT_NODE) out += c.textContent;
      else if (c.nodeType === Node.ELEMENT_NODE && !['INPUT', 'SELECT', 'TEXTAREA', 'SCRIPT', 'STYLE'].includes(c.tagName)) {
        out += ' ' + textWithoutControls(c);
      }
    });
    return out;
  }

  function nameOf(el, role) {
    const labelledBy = el.getAttribute('aria-labelledby');
    if (labelledBy) {
      const t = labelledBy.split(/\s+/).map((id) => document.getElementById(id)).filter(Boolean)
        .map((n) => n.textContent).join(' ');
      if (clean(t)) return clean(t);
    }
    if (clean(el.getAttribute('aria-label'))) return clean(el.getAttribute('aria-label'));
    if (['INPUT', 'SELECT', 'TEXTAREA'].includes(el.tagName)) {
      if (el.id) {
        const lab = document.querySelector('label[for="' + CSS.escape(el.id) + '"]');
        if (lab && clean(textWithoutControls(lab))) return clean(textWithoutControls(lab));
      }
      const wrap = el.closest('label');
      if (wrap && clean(textWithoutControls(wrap))) return clean(textWithoutControls(wrap));
      if (['button', 'submit', 'reset'].includes((el.getAttribute('type') || '').toLowerCase())) return clean(el.value);
      return clean(el.getAttribute('placeholder') || el.getAttribute('title') || '');
    }
    if (role === 'table') {
      const cap = el.querySelector('caption');
      return clean(cap ? cap.textContent : el.getAttribute('title'));
    }
    if (role === 'img') return clean(el.getAttribute('alt'));
    if (role === 'dialog' || role === 'alert') return clean(el.getAttribute('title') || (role === 'alert' ? el.textContent : ''));
    return clean(el.textContent || el.getAttribute('title') || '');
  }

  function statesOf(el, role) {
    const s = [];
    const aria = (n) => el.getAttribute('aria-' + n);
    if (aria('selected') === 'true') s.push('selected');
    if (el.checked === true || aria('checked') === 'true') s.push('checked');
    if (aria('expanded') === 'true') s.push('expanded');
    else if (aria('expanded') === 'false' || (role === 'combobox' && el.tagName === 'SELECT')) s.push('collapsed');
    if (el.disabled === true || aria('disabled') === 'true') s.push('disabled');
    if (el.required === true || aria('required') === 'true') s.push('required');
    if (aria('invalid') === 'true') s.push('invalid');
    return s;
  }

  function valueOf(el, role) {
    if (el.tagName === 'SELECT') return clean(el.selectedOptions[0] ? el.selectedOptions[0].textContent : '');
    const ac = (el.getAttribute('autocomplete') || '').toLowerCase();
    // Never expose secrets: password inputs, password managers' fields and card fields.
    if (el.tagName === 'INPUT' && (el.type || '').toLowerCase() === 'password') return null;
    if (ac.endsWith('password') || ac.startsWith('cc-')) return null;
    if (['textbox', 'searchbox', 'spinbutton', 'slider'].includes(role) && 'value' in el) return el.value === '' ? null : String(el.value);
    return null;
  }

  function isVisible(el) {
    if (el.closest('[aria-hidden="true"]') || el.closest('#' + OVERLAY_ID)) return false;
    if (typeof el.checkVisibility === 'function' && !el.checkVisibility({ visibilityProperty: true, opacityProperty: true })) return false;
    const r = el.getBoundingClientRect();
    return r.width > 0 && r.height > 0;
  }

  function submitOf(el) {
    const form = el.form || el.closest('form');
    if (!form) return null;
    const btn = form.querySelector('button[type=submit], button:not([type]), input[type=submit]');
    if (!btn) return null;
    return { name: clean(btn.getAttribute('aria-label') || btn.textContent || btn.value),
      testid: btn.getAttribute('data-testid') || btn.getAttribute('data-demo') || null };
  }

  // Visible text, title and value can differ from the accessible name; guardrails check them all.
  function altNamesOf(el, role, name) {
    if (!['button', 'link', 'menuitem', 'tab', 'option', 'checkbox', 'radio', 'switch'].includes(role)) return [];
    const out = [];
    for (const v of [el.textContent, el.getAttribute('title'), el.tagName === 'INPUT' ? el.value : null]) {
      const c = clean(v).slice(0, 120);
      if (c && c !== name && !out.includes(c)) out.push(c);
    }
    return out;
  }

  function tableRows(el) {
    if (el.tagName !== 'TABLE') return el.querySelectorAll('[role=row]').length;
    if (el.tBodies && el.tBodies.length) {
      return Array.from(el.tBodies).reduce((n, b) => n + Array.from(b.rows).filter((row) => !row.hidden).length, 0);
    }
    return Math.max(0, el.rows.length - 1);
  }

  const vw = window.innerWidth;
  const vh = window.innerHeight;
  const openDialogs = Array.from(document.querySelectorAll('dialog[open], [role=dialog], [role=alertdialog]')).filter(isVisible);
  const els = [];
  const items = [];
  const all = document.body ? document.body.querySelectorAll('*') : [];
  let docIndex = 0;
  for (const el of all) {
    docIndex += 1;
    try {
      const role = roleOf(el);
      if (!role || !KEEP.has(role) || !isVisible(el)) continue;
      if (role === 'option' && !el.closest('[role=listbox]')) continue;
      if (role === 'heading' && el.getAttribute('aria-level') && Number(el.getAttribute('aria-level')) > 3) continue;
      const r = el.getBoundingClientRect();
      const name = nameOf(el, role);
      if (!name && ['img'].includes(role)) continue;
      const item = {
        idx: els.length, doc_index: docIndex, role, name, value: valueOf(el, role), states: statesOf(el, role),
        bbox: [Math.round(r.left), Math.round(r.top), Math.round(r.width), Math.round(r.height)],
        in_viewport: r.right > 0 && r.bottom > 0 && r.left < vw && r.top < vh,
        in_dialog: openDialogs.some((d) => d === el || d.contains(el)),
        testid: el.getAttribute('data-testid') || el.getAttribute('data-demo') || null,
        href: el.tagName === 'A' && el.href ? el.href : null,
        input_type: el.tagName === 'INPUT' ? (el.getAttribute('type') || 'text').toLowerCase() : null,
        autocomplete: el.getAttribute('autocomplete'),
        form_submit_name: null, form_submit_testid: null,
        alt_names: altNamesOf(el, role, name),
        target_blank: el.getAttribute('target') === '_blank',
        download: el.tagName === 'A' && el.hasAttribute('download'),
        rows: null, headers: [],
      };
      if (['textbox', 'searchbox', 'spinbutton'].includes(role)) {
        const submit = submitOf(el);
        if (submit) { item.form_submit_name = submit.name; item.form_submit_testid = submit.testid; }
      }
      if (role === 'table') {
        item.rows = tableRows(el);
        item.headers = Array.from(el.querySelectorAll('thead th, tr:first-child th, [role=columnheader]')).slice(0, 3)
          .map((th) => clean(th.textContent));
      }
      els.push(el);
      items.push(item);
    } catch (e) {
      // One odd element must never break the whole observation.
    }
  }
  window.__demoAgentRefs = { gen: args.generation, els };
  return {
    url: location.href,
    title: document.title,
    scroll_y: Math.round(window.scrollY),
    scroll_max_y: Math.max(0, Math.round(document.documentElement.scrollHeight - vh)),
    viewport: [vw, vh],
    dialogs: openDialogs.map((d) => clean(d.getAttribute('aria-label') || d.getAttribute('title') || 'dialog')),
    items,
  };
}
