"""Opening slides for meetings (04-worker.md section 12.5, ADR 0032).

Persona option "start meetings with slides N..M": before demoing the product, the agent presents slides N to M
(1-based, inclusive) of the persona's deck, narrating each from its speaker notes and text, then returns the
stage to the product. Meeting mode (task 2.3) calls `present_opening_slides` once the stage is ready; it stops
early when `keep_going` turns false (paused, interrupted, a question to answer) and always ends on
the product.
"""

from __future__ import annotations

from collections.abc import Awaitable, Callable

import structlog

from demo_agent import contracts as c
from demo_agent.session.context import MeetingSlidesOption
from demo_agent.tools.present_slides import SlidePresenter

log = structlog.get_logger(__name__)

Narrate = Callable[[c.ToolResult], Awaitable[None]]


def opening_indices(option: MeetingSlidesOption, slide_count: int | None = None) -> range:
    """0-based slide indexes for N..M; clipped to the deck when its size is known."""
    start, stop = option.from_slide - 1, option.to_slide
    if slide_count is not None:
        stop = min(stop, slide_count)
    return range(start, max(start, stop))


async def present_opening_slides(
    presenter: SlidePresenter,
    option: MeetingSlidesOption | None,
    narrate: Narrate,
    keep_going: Callable[[], bool] = lambda: True,
) -> int:
    """Shows and narrates the opening slides; returns how many were shown. Never raises for a bad deck."""
    if option is None:
        return 0
    shown = 0
    for index in opening_indices(option):
        if not keep_going():
            break
        result = await presenter.show(str(option.deck_id), index)
        if not result.ok:
            # Past the end of the deck, deck deleted, or the stage did not answer: carry on with the product.
            log.info("slides.opening_stopped", slide_index=index, error=result.error_code)
            break
        shown += 1
        await narrate(result)
    if shown or presenter.state.on_slide:
        await presenter.back_to_product()
    return shown
