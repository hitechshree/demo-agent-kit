# Spike: meetings (task 0.8)

Decision record: [ADR 0004](../adr/0004-meeting-transport.md).

## What was possible here
`RECALL_API_KEY` is empty, so following task 0.8 no bot joined a real Zoom, Teams or Google Meet call. Built and
tested instead:
- `apps/stage`: the stage page a meeting bot would load (product video, captions, agent audio, `stage_ready`).
- `apps/worker/demo_agent/meeting/`: transport interface + fake, addressed-to-agent rules, commands, disclosure
  and the meeting-mode loop.
- `apps/worker/demo_agent/spikes/meeting_sim.py`: replays a scripted 3-person meeting (host Priya, buyers Tom and
  Aisha, agent "Eva" with STT alias "Ava") through meeting mode and checks every decision.

Run: `cd apps/worker && uv run python -m demo_agent.spikes.meeting_sim`

## Results (offline replay, scripted classifier)
Raw: [results-20261215-124747.json](meetings/results-20261215-124747.json). These are local-mode numbers.

| Check | Result |
| --- | --- |
| Decisions matching the expected outcome | 21 / 21 |
| Spoke when addressed: name first, STT alias, "hey <name>", follow-up, rep handover, chat mention | all |
| Stayed quiet: humans mid-exchange, talk about the agent, near-name words ("Aha", "era"), paused, after leave | all |
| "Eva, you can go to the reports page" treated as a request, not a leave command | yes |
| Commands applied (pause, resume, stop recording, leave) | 4 / 4, max 0.2 ms after delivery |
| "Eva, pause" 0.3 s into a 2 s answer: paused, answer cancelled and never spoken | 0.2 ms |
| Meeting-mode handling time per event, p50 / max | 0.1 / 0.2 ms |

What these numbers mean: meeting mode itself adds well under a millisecond, and no answer can delay a command, so
hard rule 10's 1 second budget is left to the provider's transcript delay. They do not include speech-to-text,
the provider's websocket, or the LLM. The follow-up rule used a scripted classifier; with a real fast model the
300 ms classifier budget decides whether follow-ups without the name are answered (local Ollama on this CPU
cannot answer in 300 ms; see the voice spike for local model speed).

## Not measured (needs a human)
| Measure from task 0.8 | Status |
| --- | --- |
| Request -> bot in lobby, per platform | SKIPPED-NEEDS-HUMAN: needs `RECALL_API_KEY` and test meetings |
| Admit -> first frame of the stage page in the call | SKIPPED-NEEDS-HUMAN |
| Meeting voice turn p50 over 20 turns per platform | SKIPPED-NEEDS-HUMAN |

Steps for a human are in HUMAN-TODO.md ("Meeting spike with a real provider").
