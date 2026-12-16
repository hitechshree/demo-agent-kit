# apps/control-plane/src/DemoAgent.PostProcessing

**Purpose:** Transcripts, briefs, lead scoring, brief delivery (task 1.11, ADR 0019).

Consumes `SessionCompleted` from queue `session.completed.postprocessing` and for each session:
1. reads the session, persona, visitor and `core.session_events` under the message's tenant (RLS);
2. cleans the transcript (`transcript.json` artefact, else `utterance.final` events): merged fragments, speaker labels,
   interrupted agent replies cut to what was spoken;
3. asks `LLM_STRONG_MODEL` for the brief (`Prompts/brief/v1.md` = 05-prompts.md section 4), validates it against
   brief.json, retries once with the errors, falls back to a facts-only brief;
4. scores the lead with the formula in `Scoring/LeadScorer.cs`, stores `core.briefs`;
5. emails the tenant's `email` integration recipients and posts to its `slack` webhooks, then publishes `BriefReady`.

Meeting sessions (task 2.6, ADR 0035) use `Prompts/brief/v2.md` and get code-built `buyer.participants` (talk time,
questions per participant, masked emails; `Meetings/`) and `meeting.outcome`. `MeetingBotStateChanged` on queue
`meeting.state.postprocessing` produces a brief for bots that ended before a worker ran the session (waiting-room
timeout, removed by the host, failed to join).

**How to run:** `dotnet run --project apps/control-plane/src/DemoAgent.PostProcessing` (needs `POSTGRES_CONNECTION`,
`RABBITMQ_URL`; see docs/build/07-infra-config.md).

**How to test:** `dotnet test apps/control-plane/tests/DemoAgent.UnitTests --filter FullyQualifiedName~PostProcessing`
(fakes only) and the `PostProcessing` integration tests against PostgreSQL.
