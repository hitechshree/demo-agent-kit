"""Unit tests of the egress allowlist helper: `python -m unittest -v test_egress_allowlist`."""

from __future__ import annotations

import hashlib
import json
import os
import socket
import unittest
import uuid

import egress_allowlist as h

SESSION = "0190a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b"
APP = "0190a1b2-c3d4-7e5f-8a9b-00000000a990"
# fakeredis / Redis for the wire test; skipped when nothing listens there.
TEST_REDIS = os.environ.get("TEST_REDIS_CONNECTION", "redis://127.0.0.1:6390/0")


class FakeRedis:
    def __init__(
        self, token: str | None, globs: list[str], app_id: str | None = None, app_globs: list[str] | None = None
    ) -> None:
        digest = hashlib.sha256(token.encode()).hexdigest() if token else None
        self.reply = [digest, json.dumps(globs), app_id]
        self.app_reply = json.dumps(app_globs) if app_globs is not None else None

    def call(self, *args: str) -> object:
        if args[:2] == ("HMGET", h.KEY_PREFIX + SESSION):
            return self.reply
        if args[:2] == ("HGET", h.APP_KEY_PREFIX + APP):
            return self.app_reply
        raise AssertionError(f"unexpected call {args!r}")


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

    def test_wildcards_broader_than_one_label_under_a_domain_are_refused(self) -> None:
        for glob in [
            "https://*.com/**",
            "https://*.io/**",
            "https://*.co.uk/**",
            "https://*.com.au/**",
            "https://a*/**",
            "https://*-x.acme.com/**",
            "https://a*.acme.com/**",
            "https://a.*.acme.com/**",
            "https://**.acme.com/**",
            "https://*.acme.*/**",
            "https://*..acme.com/**",
            "*.com",
        ]:
            self.assertFalse(h.host_allowed([glob], "x-x.acme.com", 443), glob)
            self.assertFalse(h.host_allowed([glob], "evil.com", 443), glob)
            self.assertFalse(h.host_allowed([glob], "a.b.acme.com", 443), glob)

    def test_wildcard_one_label_under_registrable_domain(self) -> None:
        self.assertTrue(h.host_allowed(["https://*.acme.co.uk/**"], "app.acme.co.uk", 443))
        self.assertTrue(h.host_allowed(["https://*.acme.de/**"], "app.acme.de", 443))
        # Conservative: any "co."/"com."/... under a two-letter TLD counts as a public suffix.
        self.assertFalse(h.host_allowed(["https://*.co.de/**"], "app.co.de", 443))
        self.assertTrue(h.host_allowed(["https://acme.com/**", "fixture-app:4000"], "fixture-app", 4000))
        self.assertTrue(h.wildcard_host_ok("app.acme.com") and h.wildcard_host_ok("*.acme.com"))
        self.assertFalse(h.wildcard_host_ok("*.org.in"))

    def test_host_case_and_trailing_dot(self) -> None:
        self.assertTrue(h.host_allowed(["https://App.Acme.com/**"], "APP.acme.com.", 443))

    def test_wildcard_globs(self) -> None:
        globs = ["https://*.acme.com/**", "*://docs.acme.io/**"]
        self.assertTrue(h.host_allowed(globs, "a.b.acme.com", 443))
        self.assertFalse(h.host_allowed(globs, "acme.com", 443))  # "*." needs a subdomain
        self.assertFalse(h.host_allowed(globs, "evilacme.com", 443))
        self.assertTrue(h.host_allowed(globs, "docs.acme.io", 80))
        self.assertTrue(h.host_allowed(globs, "docs.acme.io", 443))
        self.assertFalse(h.host_allowed(globs, "docs.acme.io", 8443))
        self.assertFalse(h.host_allowed(["https://app.acme.com:*/**"], "app.acme.com", 443))

    def test_fnmatch_specials_never_widen(self) -> None:
        self.assertFalse(h.host_allowed(["https://[a-z]cme.com/**"], "acme.com", 443))
        self.assertFalse(h.host_allowed(["https://?cme.com/**"], "acme.com", 443))

    def test_ip_literals_match_exactly(self) -> None:
        self.assertTrue(h.host_allowed(["http://10.0.0.5:4000/**"], "10.0.0.5", 4000))
        self.assertFalse(h.host_allowed(["http://10.0.0.5:4000/**"], "10.0.0.6", 4000))
        self.assertFalse(h.host_allowed(["http://10.0.0.*:4000/**"], "10.0.0.5", 4000))
        self.assertFalse(h.host_allowed(["https://*.acme.com/**", "https://*5/**"], "10.0.0.5", 443))
        self.assertTrue(h.host_allowed(["http://[::1]:4000/**"], "::1", 4000))
        self.assertTrue(h.host_allowed(["http://[::1]:4000/**"], "[::1]", 4000))
        self.assertTrue(h.host_allowed(["http://[2001:db8::1]/**"], "2001:0db8:0:0:0:0:0:1", 80))

    def test_punycode_hosts(self) -> None:
        unicode_glob = ["https://bücher.example/**"]
        self.assertTrue(h.host_allowed(unicode_glob, "xn--bcher-kva.example", 443))
        self.assertTrue(h.host_allowed(unicode_glob, "BÜCHER.example", 443))
        self.assertTrue(h.host_allowed(["https://*.bücher.example/**"], "shop.xn--bcher-kva.example", 443))
        self.assertTrue(h.host_allowed(["https://xn--bcher-kva.example/**"], "bücher.example", 443))
        self.assertFalse(h.host_allowed(unicode_glob, "xn--bcher-kva.example.evil", 443))
        self.assertFalse(h.host_allowed(["https://bü*.example/**"], "xn--bcher-kva.example", 443))
        self.assertFalse(h.host_allowed(unicode_glob, "b\u00fccher\x00.example", 443))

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

    def test_app_allowlist_overrides_session_snapshot(self) -> None:
        narrowed = FakeRedis("tok", ["https://app.acme.com/**"], APP, ["https://eu.acme.com/**"])
        self.assertEqual(h.answer("acl", f"{SESSION} app.acme.com 443", narrowed), "ERR")  # type: ignore[arg-type]
        self.assertEqual(h.answer("acl", f"{SESSION} eu.acme.com 443", narrowed), "OK")  # type: ignore[arg-type]
        expired = FakeRedis("tok", ["https://app.acme.com/**"], APP, None)
        self.assertEqual(h.answer("acl", f"{SESSION} app.acme.com 443", expired), "OK")  # type: ignore[arg-type]

    def test_unknown_session_is_refused(self) -> None:
        redis = FakeRedis(None, [])
        self.assertEqual(h.answer("auth", f"{SESSION} tok", redis), "ERR")  # type: ignore[arg-type]
        self.assertEqual(h.answer("acl", f"{SESSION} app.acme.com 443", redis), "ERR")  # type: ignore[arg-type]


class RedisWireTests(unittest.TestCase):
    """The helper's own RESP client against a real (fake)redis, keys in the writer's format (ADR 0044)."""

    def setUp(self) -> None:
        host, port = "127.0.0.1", 6390
        try:
            socket.create_connection((host, port), timeout=0.5).close()
        except OSError:
            self.skipTest("no redis at TEST_REDIS_CONNECTION")
        self.redis = h.Redis(TEST_REDIS)
        self.session = str(uuid.uuid4())
        self.app = str(uuid.uuid4())

    def tearDown(self) -> None:
        self.redis.call("DEL", h.KEY_PREFIX + self.session, h.APP_KEY_PREFIX + self.app)
        self.redis.close()

    def test_reads_session_and_app_keys(self) -> None:
        digest = hashlib.sha256(b"wire-token").hexdigest()
        key = h.KEY_PREFIX + self.session
        self.redis.call("HSET", key, "token_sha256", digest, "app_id", self.app, "url_allowlist", '["https://a.example/**"]')
        self.assertEqual(h.answer("auth", f"{self.session} wire-token", self.redis), "OK")
        self.assertEqual(h.answer("acl", f"{self.session} a.example 443", self.redis), "OK")
        self.redis.call("HSET", h.APP_KEY_PREFIX + self.app, "url_allowlist", '["https://b.example/**"]')
        self.assertEqual(h.answer("acl", f"{self.session} a.example 443", self.redis), "ERR")
        self.assertEqual(h.answer("acl", f"{self.session} b.example 443", self.redis), "OK")
        self.redis.call("DEL", key)
        self.assertEqual(h.answer("acl", f"{self.session} b.example 443", self.redis), "ERR")


if __name__ == "__main__":
    unittest.main()
