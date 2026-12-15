"""Meeting disclosure (04-worker.md section 12.4): chat text on join, one spoken sentence soon after."""

from __future__ import annotations

SPEAK_AFTER_S = 10.0


def disclosure_text(name: str, tenant: str, product: str, recorded: bool) -> str:
    recording = ", and recorded" if recorded else ""
    return (
        f"Hi, I'm {name}, an AI assistant from {tenant}. I'll show {product} live. "
        f"This call is transcribed{recording} for {tenant}. "
        f"Say '{name}, stop recording' or remove me anytime."
    )


def spoken_disclosure(name: str, tenant: str, recorded: bool) -> str:
    what = "transcribed and recorded" if recorded else "transcribed"
    return (
        f"Hi everyone, I'm {name}, an AI assistant from {tenant}; "
        f"this call is {what}, and the details are in the chat."
    )


def should_speak_disclosure(joined_at: float, now: float, host_has_spoken: bool) -> bool:
    """After the host's first utterance or 10 s in the call, whichever comes first."""
    return host_has_spoken or now - joined_at >= SPEAK_AFTER_S
