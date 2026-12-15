# Phase 2 prompt: meeting demos on Zoom, Teams and Google Meet (fresh session, plan mode on)

```text
Read CLAUDE.md, docs/spec.md (User flow B; Component 9; Meeting additions; meeting rows of Non-functional and Security),
docs/build/01 (meeting messages, meeting tools), 02 (meetings schema), 03 (section 4.4), 04 (section 12), 05 (section 3),
06 (section 2), 08 (meeting tests), and ADR 0004. Plan, then implement task by task.

PHASE 2 GOAL: the agent joins Zoom, Teams and Google Meet calls as a named participant, shares the live product as its screen,
and gives an interactive voice demo to everyone, speaking only when addressed.

TASK 2.1 Meetings schema and service
 1. Migrations for meetings.meeting_bots, meetings.participants, meetings.calendar_connections with RLS; meeting_url encryption
    using ASP.NET Data Protection with keys in the secret store; 24 h deletion job.
 2. IMeetingTransport + RecallMeetingTransport + FakeMeetingTransport. Platform detection from URL (03-api.md 4.4).
 3. Endpoints POST/GET bots, leave, pause, resume; webhook endpoint with signature check, timestamp window, idempotency.
 4. State machine: scheduled -> joining -> waiting_room -> in_call -> left | failed; invalid transitions logged and ignored.
    Waiting-room timeout 10 min -> leave + notify requester (email/Slack).
 5. Scheduled joins: Hangfire or Quartz job at join_at - 60 s.
 6. Tests: every transition with the fake; webhook replay idempotency; encryption at rest.

TASK 2.2 Stage page (production)
 1. Full 06-frontend.md section 2: layout, captions, persona badge, slide mode, paused pill, stage_ready signal, render <= 2 s.
 2. Visual regression test (Playwright screenshot) at 1280x720.

TASK 2.3 Worker meeting mode
 1. meeting/transport_ws.py: provider websocket client (audio frames, transcript, participant events) with reconnect.
 2. Own-audio exclusion and echo guard (04-worker.md 12.1).
 3. meeting/addressed.py rules 1-4 + classifier prompt (05-prompts.md 3) with 300 ms timeout; emit meeting.addressed_check.
 4. meeting/commands.py with English + Hindi phrase lists (lines/<lang>.yaml), pause/resume/stop recording/leave within 1 s.
 5. meeting/disclosure.py: chat + spoken disclosure per 12.4, once per meeting.
 6. Meeting tools: send_meeting_chat, set_presence, switch_output, present_slides, leave_meeting.
 7. Readability settings (12.6); multi-speaker tracking (participants table updates, talk time); question queue when two people ask.
 8. Participant screenshare event -> pause narration, say you'll wait, resume when it ends.
 9. Meeting caps: 60 min; leave when all humans left (30 s grace).

TASK 2.4 Slides
 1. Upload deck (PDF/PPTX -> PDF via LibreOffice headless in Ingestion) -> render slides to 1280x720 PNG + extract notes/text.
 2. present_slides tool and stage slide mode; persona option "start meetings with slides N..M".

TASK 2.5 Entry points
 1. Admin console Meetings page + "Send agent to meeting" form (06-frontend.md 3.2).
 2. Slack slash command `/demo-agent join <url> [at <HH:MM>] [app <name>]` with signature verification; replies with status updates.
 3. Calendar connections (Google, Outlook) with read-only event scopes; poll or push notifications; auto-join rule
    `invited_agent_address` (agent address configured per tenant, e.g. demo@<tenant-slug>.<domain>).
 4. Widget option "Join my meeting instead" -> POST /v1/meetings/bots with buyer-provided URL (rate-limited, 1 per visitor per day).

TASK 2.6 Meeting briefs
 1. Brief includes participants (name, talk time, questions asked by each), plus standard fields.

TASK 2.7 Tests and evals
 1. Fake-transport integration tests for: lobby timeout, admit, removed by host, two speakers at once, wake word, rep handover,
    pause/resume, stop recording, participant screenshare, network drop + rejoin.
 2. 10 meeting eval scenarios (08-testing-evals.md 5.2).
 3. LIVE_TESTS=1 scripted meetings per platform (lobby on/off, admit, remove, two speakers); document how to run them.
 4. Dashboard 5 (Meetings) and meeting alerts.

EXIT CRITERIA (measure and report):
- 30 real meetings across Zoom, Teams, Meet with a rep present, demo completed in each.
- Meeting voice turn p50 <= 1.8 s; agent interrupts humans in < 5% of meetings (manual review of recordings, log the review).
- Disclosure posted in 100%; pause/resume/stop recording/leave work in 100% of tests.
- Waiting-room timeout and removal handled cleanly with a brief still produced.
```
