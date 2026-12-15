# Reusable prompts for day-to-day work

## Fix a failing eval scenario
```text
Eval scenario <id> fails (report: <paste>). Reproduce with `uv run evals run --only <id> --providers live`.
Find the root cause category: observation, locator, guardrail, prompt, playbook, voice, or provider. Fix with the smallest
change, add a unit test or a new eval scenario as regression, rerun the full suite of that set, and report before/after.
```

## Add a new agent tool
```text
Add tool <name>(<args>) that <behaviour>. Steps: 1) JSON Schema in packages/contracts/schemas/tools, 2) make contracts,
3) handler in apps/worker/demo_agent/tools/<name>.py, 4) guardrail rules in browser/guardrails.py if it acts on the page,
5) channels list, 6) unit tests + 3 eval scenarios, 7) update tool tables in CLAUDE.md, docs/build/01-contracts.md and docs/spec.md.
```

## Change a prompt
```text
Create v<N+1> of prompt <name> in agent/prompt_templates/<name>/ with this change: <change>. Do not edit v<N>.
Run `make eval SUITE=prompts` with both versions, paste the comparison table, and switch the default only if the new version
is >= old on every set and the guardrail set stays 100%.
```

## Onboard a target app (solutions engineer)
```text
Onboard target app <name> at <url> with credentials at secret ref <path>. Run test-login, then the explorer. Review the draft
map: fix page keys and purposes, group features, add audiences and talking points from the docs at <urls>. Propose forbidden
rules for anything destructive or billing-related. Record the 10 playbooks for these requests: <list>. Run 20 eval scenarios.
Do not publish; give me the review summary with screenshots of each playbook's end state.
```

## Latency regression
```text
Voice turn p50 rose from <x> to <y> since <commit/date>. Use Tempo traces (span breakdown) to find the regressed span,
explain the cause, fix it, and show before/after over >= 100 turns from the eval runner with live providers.
```

## Security review of a change
```text
Review the diff on branch <branch> against CLAUDE.md hard rules 1-12 and docs/build/04-worker.md section 6. List any rule at risk,
missing tests, secrets in logs, tenant isolation gaps, or unsafe defaults. Fix what you find and add tests.
```

## Production incident
```text
Incident: <symptom>. Check dashboards (voice latency, reliability, capacity, meetings) and logs for the window <time range>.
Write a timeline, root cause, customer impact (tenants/sessions affected), the fix, and follow-up tasks to
docs/runbooks/incidents/<date>-<slug>.md. Do not change production config without my approval.
```
