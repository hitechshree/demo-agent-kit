"""Unit tests of the egress allowlist helper: `python -m unittest -v test_egress_allowlist`."""

from __future__ import annotations

import hashlib
import json
import unittest

import egress_allowlist as h

SESSION = "0190a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b"


class FakeRedis:
    def __init__(self, token: str | None, globs: list[str]) -> None:
        self.reply = [hashlib.sha256(token.encode()).hexdigest() if token else None, json.dumps(globs)]

    def call(self, *args: str) -> object:
        if args[:2] != ("HMGET", h.KEY_PREFIX + SESSION):
            raise AssertionError(f"unexpected call {args!r}")
        return self.reply


class AllowlistTests(unittest.TestCase):
    def test_exact_host_with_scheme_default_port(self) -> None:
        globs = ["https://app.acme.com/**"]
        self.assertTrue(h.host_allowed(globs, "app.acme.com", 443))
        self.assertFalse(h.host_allowed(globs, "app.acme.com", 80))
        self.assertFalse(h.host_allowed(globs, "evil.example", 443))

    def test_explicit_port_and_wildcard_subdomain(self) -> None:
        self.assertTrue(h.host_allowed(["http://fixture-app:4000/**"], "fixture-app", 4000))
        self.assertTrue(h.host_allowed(["https://*.acme.com/**"], "eu.acme.com", 443))
        self.assertFalse(h.host_allowed(["https://*.acme.com/**"], "acme.com.evil.example", 443))

    def test_bare_wildcards_are_refused(self) -> None:
        for glob in ["**", "*", "https://*/**", "*.*"]:
            self.assertFalse(h.host_allowed([glob], "anything.example", 443), glob)

    def test_host_case_and_trailing_dot(self) -> None:
        self.assertTrue(h.host_allowed(["https://App.Acme.com/**"], "APP.acme.com.", 443))

    def test_token_matching(self) -> None:
        digest = hashlib.sha256(b"secret-token").hexdigest()
        self.assertTrue(h.token_matches(digest, "secret-token"))
        self.assertFalse(h.token_matches(digest, "other"))
        self.assertFalse(h.token_matches(None, "secret-token"))

    def test_answer_modes(self) -> None:
        redis = FakeRedis("tok", ["https://app.acme.com/**"])
        self.assertEqual(h.answer("auth", f"{SESSION} tok", redis), "OK")  # type: ignore[arg-type]
        self.assertEqual(h.answer("auth", f"{SESSION} nope", redis), "ERR")  # type: ignore[arg-type]
        self.assertEqual(h.answer("acl", f"{SESSION} app.acme.com 443", redis), "OK")  # type: ignore[arg-type]
        self.assertEqual(h.answer("acl", f"{SESSION} evil.example 443", redis), "ERR")  # type: ignore[arg-type]
        self.assertEqual(h.answer("acl", "not-a-session app.acme.com 443", redis), "ERR")  # type: ignore[arg-type]
        self.assertEqual(h.answer("other", f"{SESSION} tok", redis), "ERR")  # type: ignore[arg-type]

    def test_unknown_session_is_refused(self) -> None:
        redis = FakeRedis(None, [])
        self.assertEqual(h.answer("auth", f"{SESSION} tok", redis), "ERR")  # type: ignore[arg-type]
        self.assertEqual(h.answer("acl", f"{SESSION} app.acme.com 443", redis), "ERR")  # type: ignore[arg-type]


if __name__ == "__main__":
    unittest.main()
