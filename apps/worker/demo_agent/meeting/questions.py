"""Question queue for meetings (task 2.3 item 7): when two people ask while the agent answers, the second
question waits its turn instead of replacing the first. One entry per person (a newer question from the same
person replaces their older one), at most `MAX_QUEUED`; pause, leave and the end of the meeting clear it.
"""

from __future__ import annotations

from collections import deque
from dataclasses import dataclass

MAX_QUEUED = 3


@dataclass(frozen=True)
class Question:
    speaker_id: str
    speaker: str
    text: str
    in_chat: bool = False


class QuestionQueue:
    def __init__(self, max_queued: int = MAX_QUEUED) -> None:
        self._max = max_queued
        self._items: deque[Question] = deque()

    def __len__(self) -> int:
        return len(self._items)

    def push(self, question: Question, *, front: bool = False) -> bool:
        """False when the queue is full (the question is dropped; the person can ask again)."""
        self._items = deque(q for q in self._items if q.speaker_id != question.speaker_id)
        if len(self._items) >= self._max:
            return False
        if front:
            self._items.appendleft(question)
        else:
            self._items.append(question)
        return True

    def pop(self) -> Question | None:
        return self._items.popleft() if self._items else None

    def clear(self) -> None:
        self._items.clear()
