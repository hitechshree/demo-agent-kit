# Runbook: live meeting tests and the phase 2 exit criteria

Everything here joins **real** Zoom, Teams and Google Meet calls through Recall.ai. It costs money and needs people
in the call, so it never runs by default (hard rule 11: only with `LIVE_TESTS=1`). The fake-transport equivalents run
in every `make test` / `make eval` (ADR 0040).

## Before you start
1. Recall.ai account and keys in `.env`: `RECALL_API_KEY`, `RECALL_REGION`, `RECALL_WEBHOOK_SECRET`; the Recall
   webhook points at `https://<public host>/v1/hooks/meeting-provider` (HUMAN-TODO item 33).
2. The stack runs (`make up`) and is reachable from Recall (public URL for the webhook and the stage page).
3. A test tenant with an app that has a published map and a persona; an editor JWT for it.
4. One test meeting per platform, owned by you, with test accounts only. Never use a customer meeting.
5. For the two-speaker test and every voice check: the Recall -> worker relay (BLOCKERS B-015). Without it the bot
   joins and leaves correctly but the worker never hears the meeting.

## Scripted tests (`apps/worker/tests/live/test_meetings_live.py`)
```bash
cd apps/worker
export LIVE_TESTS=1 LIVE_MEETINGS_API_URL=https://<gateway> LIVE_MEETINGS_TOKEN=<editor JWT> LIVE_MEETINGS_APP_ID=<uuid>
export LIVE_MEETING_URL_ZOOM=... LIVE_MEETING_URL_TEAMS=... LIVE_MEETING_URL_MEET=...   # never commit or paste these
uv run pytest -m live tests/live/test_meetings_live.py -s                   # lobby on/admit/remove, lobby off/pause/leave
LIVE_MEETINGS_SLOW=1 uv run pytest -m live tests/live/test_meetings_live.py -s -k lobby_timeout   # +10 min each
LIVE_MEETINGS_RELAY=1 uv run pytest -m live tests/live/test_meetings_live.py -s -k two_speakers   # needs the relay
```
`-s` shows the `>>> OPERATOR:` lines: what the person in the meeting must do next (admit, remove, speak). Set the
meeting's lobby/waiting room ON for `lobby_on_*` and OFF for `lobby_off_*`. Each test checks the bot states, the leave
reason and that a brief with the right `meeting.outcome` is produced.

## Exit criteria (prompts/phase-2-meetings.md) and how to measure them
| Criterion | How |
| --- | --- |
| 30 real meetings across Zoom, Teams, Meet with a rep present, demo completed in each | Run 10 per platform with a rep. Record per meeting: platform, date, bot id, demo completed (yes/no), notes. Keep the log in `docs/spikes/meetings/live-<date>.md`. |
| Meeting voice turn p50 <= 1.8 s | Dashboard 5 "Meeting voice turn" over the test window, or `histogram_quantile(0.5, sum by (le) (rate(voice_turn_latency_ms_bucket{channel="meeting"}[<window>])))`. |
| Agent interrupts humans in < 5% of meetings | Record the meetings (tenant recording on, participants informed). Review each recording; count meetings where the agent started speaking while a human was mid-sentence. Log meeting id, reviewer, timestamps in the same file. |
| Disclosure posted in 100% | Per meeting: chat disclosure visible on join, spoken disclosure after the host's first words or 10 s. |
| pause/resume/stop recording/leave work in 100% of tests | In each of 3 meetings per platform: say each command, type it in chat, and use the admin console buttons; the effect is within 1 s. |
| Waiting-room timeout and removal handled cleanly with a brief still produced | `lobby_on_admit_then_remove` and `lobby_timeout_*` per platform. |

Fake-transport numbers already measured (no real meetings): see ADR 0040 "Measured".
