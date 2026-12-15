# 0008: Fixture app stack

- Status: accepted (autonomous build; awaiting human review)
- Date: 2026-12-15

## Decision
Server-rendered HTML written in strict TypeScript and executed directly by Node 24+ (built-in type stripping), using
only `node:http`. Small inline scripts provide the client behaviour the tests need (tabs, live search, invoice lines,
dialog, delayed content). Tests: `node:test` for data and HTTP, Playwright for every route by accessible role and name.

## Why
Zero runtime dependencies, no build step, fully deterministic, real ARIA roles (native `select`, `input type=search`,
`input type=number`, `dialog`) so the worker's observation builder sees realistic accessibility trees.

## Consequences
- `role=button` anchors are used for "Create invoice" and "Export" (link semantics with button role), which also
  exercises role handling in the locator code.
- Login sessions are in memory; restarting the app logs everyone out (fine for tests).
