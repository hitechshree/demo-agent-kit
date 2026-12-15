# 0009: Browser control: observation, guardrails and agent loop (task 0.5)

- Status: accepted (autonomous build; awaiting human review)
- Date: 2026-12-15

## Decisions
1. **Element collection in page JS, logic in Python.** `browser/collect.js` reads roles, accessible names, states,
   boxes, `href` and `download` from the DOM and keeps element handles in a JS map (`window.__demoAgentRefs`) for
   one observation generation, so the page DOM is not modified. Ordering, the 80-element cap, `[blocked]` marking
   and the exact text format live in `browser/observation.py` and are unit-tested plus golden-tested on 5 fixture
   pages. Accessible names are a practical subset of the ARIA name algorithm (labelledby, aria-label, `<label>`,
   placeholder, text content), enough for server-rendered apps; the Chromium accessibility tree can replace it if
   a tenant app needs more.
2. **Locators** resolve the captured handle and confirm it against role + exact name, then testid, then exact
   text. If none is unique, a transient `data-demo-agent-target` attribute is set on the still-attached handle.
   CSS paths are never generated (the spec's step 4 is covered by the captured handle).
3. **Guardrail order** follows 04-worker section 6. Additions, all deny-by-default:
   - URLs are normalized before matching: scheme/host lower-cased, IDNA, default ports dropped, percent-decoding
     up to 3 times, dot segments resolved. `javascript:`/`data:`/`file:`/`blob:` URLs are refused.
   - Links are checked by their `href` before a click. Off-allowlist main-frame navigations started by the page
     itself are answered with HTTP 204 at the network layer, so the current page stays on screen.
   - Never-press also matches the stems `delete|remove|destroy|deactivate` inside compound words ("Undelete").
     Tenants can list exact element names as exceptions (`never_press_exceptions`).
   - `type_text(submit=true)` also checks the form's submit button against element rules and never-press.
   - `<a download>` elements are marked `[blocked]` and refused before clicking. Chromium cancels downloads without
     raising an event when `accept_downloads=False`, and the event that does fire can arrive after the page has
     settled; checking before the click is deterministic. Attachments served without the attribute are caught in
     the route handler from `Content-Disposition` and answered with 204.
4. **LLM providers.** `OllamaProvider` (native API) and `OpenAICompatProvider` (OpenAI API shape, also used
   keyless against Ollama's `/v1`) are the two real adapters. Vendor adapters are registered only when their key
   exists. Output is capped at 400 tokens. Qwen-style `<think>` blocks are stripped.
5. **Agent loop small-model mitigations**, measured in docs/spikes/browser.md:
   - After each tool step the screen update ends with one line restating the buyer's request ("If the screen now
     shows what they asked for, reply ... and do not call a tool"). This sits outside the untrusted tags.
   - If a reply announces an action ("I'll open...", "Let me...") but calls no tool, the loop nudges it to act, at
     most 3 times per turn. `ACTION_NUDGE=0` turns it off.
   - Element ids written as `"[12]"` or `"12"` are accepted.
   - Older in-turn screens are only replaced past a 16k-character budget, because rewriting earlier messages
     defeats the model server's prefix cache (8 s versus 50-120 s per call on CPU).

6. **Hardening after an independent security review** (all covered by regression tests):
   - Guardrails check the element's visible text, title and value as well as its accessible name. They re-check
     the live element right before acting (text or `href` may change after the observation). They check the
     option chosen in `select_option`, and the submit button's testid for `type_text(submit=true)`.
   - Names are NFKC-normalized, invisible characters are removed, and `-`/`_` count as spaces before the
     never-press match. The list is wider: sign-off variants, invitations, cancel plan or subscription, pay, buy
     now, place order, erase, wipe, terminate, revoke, unsubscribe, clear all.
   - Forbidden URL and request globs match case-insensitively, with and without a trailing slash, using
     `fullmatch` with DOTALL. URLs containing control characters are refused.
   - `confirm()` dialogs whose text matches never-press are dismissed, even after an allowed click.
   - Values of `*password` and `cc-*` autocomplete fields are never shown in observations. `type_text` into
     `*password` fields is refused.
   - One tool per LLM step: further calls in the same response are answered "not run", because the first action
     renumbers element ids. Observation failures and unexpected executor errors become tool results instead of
     ending the session. Tool-result messages are tag-neutralized like screen text.
   - Known limit: navigations inside iframes are not allowlist-checked (only the main frame and popups are).
     Iframes cannot change the top-level page, and the agent cannot target iframe content today.

## Consequences
- The demo_system prompt text is unchanged from 05-prompts section 1. The two in-loop hints are harness text, kept
  short, and can be removed for strong models if evals show no benefit.
- A refusal (FORBIDDEN, NAVIGATION_BLOCKED, PASSWORD_FIELD) never counts toward the strong-model escalation.
- Screenshot folders from spike runs are git-ignored; only aggregated `results-*.json` files are committed.
