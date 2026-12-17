"""Own-audio exclusion and echo guard (04-worker.md section 12.1).

Per-participant audio: frames from the bot's participant id are dropped, everyone else always passes (so a
person can still barge in). Mixed audio (no participant id): nothing reaches STT while the agent speaks and
for a 250 ms tail after, because the mix contains the agent's own voice.
"""

from __future__ import annotations

import time
from collections.abc import Callable

from demo_agent.meeting.events import AudioFrame

ECHO_TAIL_S = 0.25


class EchoGuard:
    def __init__(self, bot_participant_id: str, clock: Callable[[], float] = time.monotonic) -> None:
        self._bot = bot_participant_id
        self._clock = clock
        self._speaking = 0
        self._quiet_since: float | None = None
        self.dropped_frames = 0

    @property
    def speaking(self) -> bool:
        return self._speaking > 0

    def speaking_started(self) -> None:
        self._speaking += 1

    def speaking_ended(self) -> None:
        self._speaking = max(0, self._speaking - 1)
        if self._speaking == 0:
            self._quiet_since = self._clock()

    def gated(self) -> bool:
        """True while mixed audio must not reach STT."""
        if self._speaking:
            return True
        return self._quiet_since is not None and self._clock() - self._quiet_since < ECHO_TAIL_S

    def allows(self, frame: AudioFrame) -> bool:
        if frame.participant_id == self._bot:
            ok = False
        elif frame.participant_id is None:
            ok = not self.gated()
        else:
            ok = True
        if not ok:
            self.dropped_frames += 1
        return ok
