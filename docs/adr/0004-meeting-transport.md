# 0004: Meeting transport and meeting mode (task 0.8)

- Status: accepted for the fake path; the Recall.ai adapter is pending a key (autonomous build; awaiting human review)
- Date: 2026-12-15

## Context
The agent joins Zoom, Microsoft Teams and Google Meet calls through Recall.ai Output Media (CLAUDE.md stack table):
the provider bot loads our stage page and streams it into the call as its camera/screen, and sends meeting audio
and transcripts to the worker over a real-time websocket (04-worker section 12.1). Task 0.8 asks for a real bot in
three test meetings and latency numbers, but says to skip real calls and build only fakes when `RECALL_API_KEY` is
empty. It is empty here, and the autonomous rules forbid creating provider accounts or keys.

## Decisions
1. **`MeetingTransport` is the worker's only view of a meeting** (`meeting/transport_ws.py`). It delivers
   speaker-attributed final `Utterance`s, `ChatPost`s and `BotStateChange`s (contract enum `MeetingBotState`), and
   accepts `send_chat`, `speak` and `leave`. The bot's own audio and chat are dropped by participant id
   (`is_own`). In the real path `speak` is not a transport call: the agent's TTS plays into the LiveKit room and
   the stage page carries it into the meeting; the method exists so the fake can record what would be heard.
2. **`FakeMeetingTransport` is the default** whenever no provider key is set (07-infra-config: "meetings disabled
   if empty (fake transport used)"). It replays a script; with a `VirtualClock` the gaps between events advance
   the clock instead of sleeping, so timing rules (20 s follow-up window, 4 s mid-exchange guard, 10 s spoken
   disclosure) are testable without waiting.
3. **Addressed decision** (`meeting/addressed.py`) implements 12.2 in this order: wake word (name or a persona
   STT alias in the first 5 words, or "hey <name>"), rep handover (rep + name + an imperative within 3 words
   after the name), the two-humans guard, then the follow-up rule through the `meeting_addressed` prompt
   (05-prompts section 3) on the fast model with a 300 ms timeout and 0.7 confidence. A timeout, provider error
   or malformed reply means "not addressed". Chat mentions are rule 4.
   - **Assumption (narrower than the spec):** Levenshtein <= 1 applies only to tokens and names of 4+ letters,
     and never to common words ("even", "every"). For a 3-letter name such as Eva, one edit matches ordinary
     words ("era", "eve", "aha"), so short names match exactly or through the persona's configured STT
     spellings (the spec's own example lists "Eva", "Ava" as aliases).
   - Utterances whose speaker name is the persona's name are dropped as echo (the bot's speech transcribed
     back under another id). The full echo gate for mixed audio (no STT while the agent speaks + 250 ms) needs
     the real audio path and is Phase 2.
4. **Commands** (`meeting/commands.py`) must come right after the agent's name (after fillers like "please");
   leave and resume phrases must also end the utterance, so "Eva, you can go to the reports page" and "Eva, go
   ahead and show invoices" are requests, not commands. Order: stop recording, pause, leave, resume.
5. **Answers never block commands.** `MeetingMode` keeps reading events while an answer is prepared and spoken
   (a task); a pause or leave cancels it, a reply that arrives after a pause is dropped, and the newest
   addressed request replaces one still being answered. Each event is handled in isolation: a failing reply,
   classifier or TTS call is logged and skipped, so the agent keeps obeying commands (hard rule 10). Stop
   recording calls `MeetingTransport.stop_recording()` and always answers in chat. Nothing is said before the
   chat disclosure has been posted.
6. **Stage page** (`apps/stage`) is a 1280x720 Vite + livekit-client page: the agent's `product` track
   full-frame, the last two caption lines (rendered as text only), the agent's audio only, and a `stage_ready`
   message with the first-frame time (retried if publishing fails). The LiveKit server URL is a build setting
   (`VITE_LIVEKIT_URL`) and the page's CSP allows websockets only to that server; only the room token comes from
   the URL (`?t=`, removed from the address bar once read), so a crafted link cannot send it elsewhere.

## Consequences
- Not measured (SKIPPED-NEEDS-HUMAN, see HUMAN-TODO): request -> bot in lobby, admit -> first frame, and meeting
  voice-turn p50 per platform. They need a Recall.ai key, three test meetings and someone to admit the bot.
- The Recall.ai adapter is Phase 2 work (`DemoAgent.Meetings` behind `IMeetingTransport`, plus a worker-side
  websocket client that maps provider events onto `Utterance` / `ChatPost` / `BotStateChange`). Which real-time
  feed to use (per-participant audio vs mixed audio + transcript) is decided then, against the provider's docs.
- The stage page's avatar overlay, slide mode and paused pill (06-frontend section 2) are Phase 2.
