# AI Demo Agent: developer entry points. Run `make help` for the list.
SHELL := bash
COMPOSE := docker compose -f infra/docker-compose.yml --env-file .env
SUITE ?= smoke
PROVIDERS ?= fake
EVALS := evals/runner
CP := apps/control-plane/DemoAgent.sln
WORKER := apps/worker

.DEFAULT_GOAL := help
.PHONY: help up down migrate seed contracts openapi lint fmt test test-integration e2e eval eval-baseline test-live load

help: ## Show this help
	@grep -hE '^[a-zA-Z0-9_-]+:.*?## ' $(MAKEFILE_LIST) | awk 'BEGIN {FS = ":.*?## "}; {printf "  %-16s %s\n", $$1, $$2}'

up: ## Start the local stack (docker compose), migrate and seed
	$(COMPOSE) up -d --build --wait --wait-timeout 120
	$(MAKE) migrate
	$(MAKE) seed

down: ## Stop the local stack
	$(COMPOSE) down

# Host-side database commands: .env holds container host names, so these connect to DB_HOST:DB_PORT
# (local Postgres without Docker: `make migrate DB_PORT=5433`, see infra/scripts/local-postgres.sh).
DB_HOST ?= localhost
DB_PORT ?= 5432
DB_ENV = DB_HOST=$(DB_HOST) DB_PORT=$(DB_PORT) bash infra/scripts/db-env.sh

migrate: ## Apply database migrations
	$(DB_ENV) dotnet run --project apps/control-plane/src/DemoAgent.Core.Api -- migrate

seed: ## Load seed data (02-database.md section 5)
	$(DB_ENV) dotnet run --project apps/control-plane/src/DemoAgent.Core.Api -- seed

openapi: ## Regenerate packages/contracts/schemas/api/openapi.json from Core.Api (CI fails on drift)
	UPDATE_OPENAPI=1 dotnet test apps/control-plane/tests/DemoAgent.UnitTests --filter "FullyQualifiedName~OpenApiDocumentTests"
	node apps/admin-console/scripts/sync-contracts.mjs

contracts: ## Regenerate C# and Python code from JSON Schemas
	bash packages/contracts/codegen/gen-python.sh
	bash packages/contracts/codegen/gen-csharp.sh

lint: ## Run all linters and type checks
	@if [ -f $(WORKER)/pyproject.toml ]; then (cd $(WORKER) && uv run ruff check . && uv run ruff format --check . && uv run mypy) || exit 1; fi
	@if [ -f $(EVALS)/pyproject.toml ]; then (cd $(EVALS) && uv run ruff check . && uv run ruff format --check . && uv run mypy) || exit 1; fi
	@if [ -f $(CP) ]; then dotnet build $(CP) -warnaserror --nologo -v q || exit 1; fi
	@for app in fixture-app widget stage admin-console; do if [ -f apps/$$app/package.json ]; then (cd apps/$$app && npm run --if-present lint) || exit 1; fi; done
	@if [ -f apps/widget/package.json ]; then (cd apps/widget && npm run size) || exit 1; fi  # bundle budget, ADR 0018

fmt: ## Format all code
	@if [ -f $(WORKER)/pyproject.toml ]; then cd $(WORKER) && uv run ruff format . && uv run ruff check --fix .; fi
	@if [ -f $(CP) ]; then dotnet format $(CP); fi

test: ## Run unit tests for every app (no paid providers, no Docker needed)
	@if [ -f $(WORKER)/pyproject.toml ]; then (cd $(WORKER) && uv run pytest tests/unit -q) || exit 1; fi
	@if [ -f $(EVALS)/pyproject.toml ]; then (cd $(EVALS) && uv run pytest -q -m "not integration") || exit 1; fi
	@if [ -f $(CP) ]; then dotnet test $(CP) --filter "Category!=Integration" --nologo -v q || exit 1; fi
	@for app in fixture-app widget stage admin-console; do if [ -f apps/$$app/package.json ]; then (cd apps/$$app && npm test) || exit 1; fi; done

test-integration: ## Integration tests (need Docker for Testcontainers)
	dotnet test $(CP) --filter "Category=Integration" --nologo
	cd $(WORKER) && uv run pytest tests/integration -q
	cd $(EVALS) && uv run pytest -q -m integration

e2e: ## Playwright end-to-end tests
	@for app in fixture-app widget stage admin-console; do if [ -f apps/$$app/package.json ]; then (cd apps/$$app && npm run --if-present e2e) || exit 1; fi; done

eval: ## Run agent evals: make eval SUITE=smoke|nightly|meetings [PROVIDERS=fake|live] (live needs LIVE_TESTS=1)
	cd $(EVALS) && uv run evals run --suite $(SUITE) --app fixture --providers $(PROVIDERS) --out ../reports/$$(date +%Y%m%d-%H%M%S)

eval-baseline: ## Update evals/baseline.json from the latest nightly report (main only, manual)
	cd $(EVALS) && uv run evals baseline --from ../reports --suite nightly

test-live: ## Tests against paid providers (requires LIVE_TESTS=1 and keys)
	@if [ "$$LIVE_TESTS" != "1" ]; then echo "Set LIVE_TESTS=1 to run live tests"; exit 1; fi
	cd $(WORKER) && uv run pytest -m live -q

load: ## Load tests (k6 for API, worker load script)
	k6 run infra/load/api.js
