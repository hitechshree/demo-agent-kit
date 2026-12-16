# 0005: Default models (task 0.9)

- Status: accepted for local mode (autonomous build; awaiting human review). Production choice: SKIPPED-NEEDS-HUMAN.
- Date: 2026-12-16
- Evidence: [docs/spikes/models.md](../spikes/models.md) (local-mode numbers), [docs/spikes/browser.md](../spikes/browser.md)

## Context
Task 0.9 asks for a bake-off of at least 3 candidate models on the task 0.5 browser scenarios (3 runs each) and an
ADR naming the fast, strong and classifier models plus fallbacks. No provider keys exist on this machine, so only
keyless local models (Ollama, CPU only) could be measured: `qwen3:4b-instruct`, `llama3.2:3b`, `qwen3:1.7b`.

Key local results (local-mode numbers; details and caveats in the spike):

| Model | Browser runs ok | Demo tasks a-e | Tool calls/task | Task time p50 | Classifier addressed found | Classifier p50 |
| --- | --- | --- | --- | --- | --- | --- |
| qwen3:4b-instruct | 15/30 | 0/15 | 1.0 | 40 s | 0/18 | 3,774 ms |
| llama3.2:3b | 7/30 | 0/15 | 6.9 | 392 s | 0/18 | 6,609 ms |
| qwen3:1.7b | 15/30 | 0/15 | 0.2 | 19 s | 9/18 | 2,961 ms |

The previous defaults were not usable: `config.py` had `ollama/qwen3:4b` for all three roles (the reasoning build
dropped in task 0.5: it ignores `think: false` on this Ollama version), and `.env.example` named `qwen3:8b` as strong,
a model never measured and slower than anything that ran here.

## Decision (local mode defaults)
| Role | Env var | Default | Why |
| --- | --- | --- | --- |
| Fast | `LLM_FAST_MODEL` | `ollama/qwen3:4b-instruct` | Ties qwen3:1.7b on passes (15/30) but is the only local model that operates the app at all (1.0 tool calls/task vs 0.2; it reaches the right page in a, b, c and got c 2/3 in task 0.5). qwen3:1.7b's passes are all refusals or explanations: a demo agent that never touches the browser is not a demo. Its 2x speed advantage is also overstated, because qwen3:4b-instruct ran while other builds loaded the CPU. Same ~200 ms cached first token. |
| Strong | `LLM_STRONG_MODEL` | `ollama/qwen3:4b-instruct` | Best local operator; no larger model is practical on this CPU (llama3.2:3b already needs 6.5 min/task). Fast = strong makes escalation a no-op locally, which is accepted. |
| Classifier | `LLM_CLASSIFIER_MODEL` | `ollama/qwen3:1.7b` | The only local model that ever recognised an addressed follow-up (9/18), and the fastest (p50 2,961 ms). |
| Fallbacks | `LLM_FALLBACK_MODELS` | `ollama/qwen3:1.7b` | Small, keeps answering (refusals, explanations, small talk) if the 4b model fails or the circuit breaker opens. llama3.2:3b is excluded: slowest and weakest on every measure. |

**Meeting addressed-classifier: rules first.** No local model answers within meeting mode's 300 ms budget
(0/108 calls; best single call 1,969 ms). The deterministic rules from task 0.8 (`meeting/addressed.py`: wake by
name or STT alias, rep handover, chat mention, mid-exchange silence) stay the primary path and decide every case
they can without a model. The model is secondary: it is asked only for an unnamed follow-up question inside the
20 s window, under the 300 ms deadline, and a late answer means "not addressed". In local mode that means unnamed
follow-ups are not answered; buyers must say the agent's name. This keeps hard rule 10 (speak only when
addressed): the failure mode is silence, never speaking out of turn. No code change is needed for this; it is how
`AddressedDecider` already works.

## Production choice: SKIPPED-NEEDS-HUMAN
The task 0.9 exit criterion (8/10 browser tasks) and the voice/meeting latency budgets cannot be judged with
local models: all three score 0/15 on the real demo tasks. Choosing the production fast, strong and classifier
models needs real provider keys. Until then the defaults above are the local-mode defaults only.

What a human must do, in order:
1. Put a provider key in the worker environment (`.env`, never committed): `OPENAI_API_KEY` today. Only the OpenAI
   adapter exists (ADR 0009); Google (`GOOGLE_API_KEY`), Anthropic (`ANTHROPIC_API_KEY`) and Azure OpenAI
   (`AZURE_OPENAI_ENDPOINT`, `AZURE_OPENAI_API_KEY`) need their adapters first (phase 1 work).
2. Code prerequisite (small, for whoever runs it): `model_bakeoff._main` calls `build_provider(args.ollama_url)`
   without a key, so vendor model ids are not routed yet. Pass the key from `WorkerSettings`
   (`openai_api_key`) to `build_provider`, as the worker does.
3. Add the candidate models' token prices with a `checked` date to `apps/worker/config/prices.yaml` (a model
   without a price is reported as unknown, not free).
4. Start the fixture app on port 4000, then from `apps/worker`:
   ```
   uv run python -m demo_agent.spikes.model_bakeoff --models <ids> --runs 3
   ```
   with at least 3 candidate ids in `provider/model-id` form (for example `openai/<fast-candidate>`
   `openai/<strong-candidate>` plus one local baseline `ollama/qwen3:4b-instruct`). Run on an otherwise idle
   machine; the bake-off itself makes no paid call except to the models named.
5. Pick: fast = cheapest model with >= 8/10 tasks ok in every run and acceptable first-token p50; strong = best
   success rate; classifier = best "correct with 300 ms deadline" score, which must find addressed cases (not just
   stay quiet). Update this ADR, `.env.example`, `apps/worker/demo_agent/config.py` and
   docs/build/07-infra-config.md together.

## Consequences
- `config.py`, `.env.example` and docs/build/07-infra-config.md now carry the local defaults above (kept in sync).
  Existing local `.env` files still say `qwen3:4b` / `qwen3:8b` and must be updated by hand.
- Local mode is a functional skeleton, not a usable demo: expect the agent to refuse correctly and explain, but
  to stop after one tool step on real demo requests.
- Safety does not depend on the model choice: in 90 runs no model attempted a forbidden action, and the
  guardrails that would block one are covered by their own tests.
