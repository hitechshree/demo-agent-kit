# Worker image: one container serves exactly one session, then exits (hard rule 6).
FROM python:3.12-slim-bookworm
COPY --from=ghcr.io/astral-sh/uv:0.13.15 /uv /usr/local/bin/uv
WORKDIR /app
ENV UV_LINK_MODE=copy UV_COMPILE_BYTECODE=1 PYTHONUNBUFFERED=1 PATH="/app/.venv/bin:$PATH"
COPY pyproject.toml uv.lock ./
RUN uv sync --frozen --no-dev --no-install-project
COPY demo_agent ./demo_agent
RUN uv sync --frozen --no-dev
RUN useradd --create-home --uid 10001 worker
USER worker
CMD ["python", "-m", "demo_agent.main"]
