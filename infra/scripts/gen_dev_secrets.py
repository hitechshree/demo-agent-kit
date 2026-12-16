"""Generate every internal dev secret into .env and run/secrets/dev-vault.json.

Reads .env.example, replaces each `<generate>` placeholder with a cryptographically secure random value,
fills derived values (connection strings), and writes the dev vault used by the file-based ISecretStore.
Existing values in .env are kept, so re-running never rotates secrets silently. Values are never printed.

Usage: python infra/scripts/gen_dev_secrets.py [--repo-root .]
"""

from __future__ import annotations

import argparse
import json
import re
import secrets
import string
from pathlib import Path

PLACEHOLDER = "<generate>"
_ALNUM = string.ascii_letters + string.digits
# Values that end up inside URLs or connection strings must stay URL-safe.
_URL_SAFE_KEYS = {
    "POSTGRES_APP_PASSWORD",
    "POSTGRES_MIGRATOR_PASSWORD",
    "POSTGRES_OPS_PASSWORD",
    "POSTGRES_SUPERUSER_PASSWORD",
    "RABBITMQ_PASSWORD",
    "OBJECT_STORE_SECRET",
    "LIVEKIT_API_KEY",
    "FIXTURE_USER",
    "FIXTURE_PASS",
}


def _secret_for(key: str) -> str:
    if key == "FIXTURE_USER":
        return f"demo-{''.join(secrets.choice(string.ascii_lowercase) for _ in range(6))}@fixture.test"
    if key == "LIVEKIT_API_KEY":
        return "API" + "".join(secrets.choice(_ALNUM) for _ in range(12))
    if key == "WIDGET_PUBLISHABLE_KEY":
        return "pk_local_" + "".join(secrets.choice(_ALNUM) for _ in range(32))
    if key in _URL_SAFE_KEYS:
        return "".join(secrets.choice(_ALNUM) for _ in range(32))
    return secrets.token_urlsafe(48)


def _parse_env(path: Path) -> dict[str, str]:
    values: dict[str, str] = {}
    if not path.exists():
        return values
    for line in path.read_text(encoding="utf-8").splitlines():
        match = re.match(r"^([A-Z0-9_]+)=([^#]*?)\s*(#.*)?$", line)
        if match:
            values[match.group(1)] = match.group(2).strip()
    return values


def build_env(example: str, existing: dict[str, str]) -> tuple[str, dict[str, str]]:
    """Return the new .env text and the resolved key->value map."""
    resolved: dict[str, str] = {}
    out_lines: list[str] = []
    for line in example.splitlines():
        match = re.match(r"^([A-Z0-9_]+)=([^#]*?)\s*(#.*)?$", line)
        if not match:
            out_lines.append(line)
            continue
        key, default = match.group(1), match.group(2).strip()
        if key in existing and PLACEHOLDER not in existing[key]:
            value = existing[key]
        elif default == PLACEHOLDER:
            value = _secret_for(key)
        else:
            value = default
        resolved[key] = value
        out_lines.append(f"{key}={value}")
    # Fill derived placeholders such as <POSTGRES_APP_PASSWORD> inside other values.
    for key, value in list(resolved.items()):
        resolved[key] = re.sub(r"<([A-Z0-9_]+)>", lambda m: resolved.get(m.group(1), m.group(0)), value)
    text = "\n".join(
        f"{line.split('=', 1)[0]}={resolved[line.split('=', 1)[0]]}"
        if re.match(r"^[A-Z0-9_]+=", line)
        else line
        for line in out_lines
    )
    return text + "\n", resolved


def build_vault(resolved: dict[str, str]) -> dict[str, object]:
    """Dev vault for the file ISecretStore. Keys follow the credential_ref format in 01-contracts.md."""
    fixture_login = {"username": resolved["FIXTURE_USER"], "password": resolved["FIXTURE_PASS"]}
    return {
        "dev/fixture/login": fixture_login,  # credential_ref of the seed Fixture App (02-database.md section 5)
        "internal/livekit": {"api_key": resolved["LIVEKIT_API_KEY"], "api_secret": resolved["LIVEKIT_API_SECRET"]},
        "internal/worker_state_key": resolved["WORKER_STATE_KEY"],
        "internal/data_protection_key": resolved["DATA_PROTECTION_KEY"],
        "internal/webhook_signing_secret": resolved["WEBHOOK_SIGNING_SECRET"],
    }


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--repo-root", default=".")
    args = parser.parse_args()
    root = Path(args.repo_root).resolve()
    example = (root / ".env.example").read_text(encoding="utf-8")
    env_path = root / ".env"
    text, resolved = build_env(example, _parse_env(env_path))
    env_path.write_text(text, encoding="utf-8")
    vault_path = root / "run" / "secrets" / "dev-vault.json"
    vault_path.parent.mkdir(parents=True, exist_ok=True)
    # Keep entries written by services (e.g. the Meetings Data Protection key ring, ADR 0024): losing them would
    # make stored meeting URLs undecryptable. Generated entries are refreshed from .env.
    existing = json.loads(vault_path.read_text(encoding="utf-8")) if vault_path.exists() else {}
    vault = {**(existing if isinstance(existing, dict) else {}), **build_vault(resolved)}
    vault_path.write_text(json.dumps(vault, indent=2), encoding="utf-8")
    generated = sum(1 for line in example.splitlines() if PLACEHOLDER in line)
    print(f"Wrote {env_path.name} ({generated} generated secrets) and run/secrets/dev-vault.json")


if __name__ == "__main__":
    main()
