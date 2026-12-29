import contextlib
import io
import json
import unittest

from probe_release import ProbeError, origin, probe


class ProbeReleaseTests(unittest.TestCase):
    def setUp(self):
        self.public = "https://example.test"
        self.backend = "http://backend:8080"
        self.responses = {
            self.backend + "/health/live": (200, "text/plain", b"Healthy"),
            self.backend + "/health/ready": (200, "text/plain", b"Healthy"),
            self.public + "/api/public/product": self.json({"key": "demo", "workspaceBaseDomain": "example.test"}),
            self.public + "/.well-known/openid-configuration": self.json({
                "issuer": self.public + "/", "token_endpoint": self.public + "/api/system/Auth/login",
                "jwks_uri": self.public + "/.well-known/jwks"}),
            self.public + "/.well-known/jwks": self.json({"keys": [{"kty": "RSA", "n": "fixture", "e": "AQAB"}]}),
            self.public + "/bff/session": (401, "application/problem+json", b"{}"),
        }

    @staticmethod
    def json(value):
        return 200, "application/json", json.dumps(value).encode()

    def run_probe(self, bff=True):
        with contextlib.redirect_stdout(io.StringIO()):
            probe(self.public, self.backend, "demo", "example.test", bff, self.responses.__getitem__)

    def test_complete_probe_and_bff_optional(self):
        self.run_probe()
        del self.responses[self.public + "/bff/session"]
        self.run_probe(False)

    def test_fails_unhealthy_storage(self):
        self.responses[self.backend + "/health/ready"] = (503, "text/plain", b"Unhealthy")
        with self.assertRaisesRegex(ProbeError, "readiness"):
            self.run_probe()

    def test_fails_spa_and_wrong_product(self):
        path = self.public + "/api/public/product"
        for response in [(200, "text/html", b"<html>SPA</html>"),
                         self.json({"key": "other", "workspaceBaseDomain": "example.test"})]:
            self.responses[path] = response
            with self.assertRaisesRegex(ProbeError, "public product"):
                self.run_probe()

    def test_fails_wrong_issuer_and_private_key(self):
        path = self.public + "/.well-known/openid-configuration"
        previous = self.responses[path]
        self.responses[path] = self.json({"issuer": "http://example.test/"})
        with self.assertRaisesRegex(ProbeError, "issuer"):
            self.run_probe()
        self.responses[path] = previous
        self.responses[self.public + "/.well-known/jwks"] = self.json(
            {"keys": [{"kty": "RSA", "n": "fixture", "e": "AQAB", "d": "bad"}]})
        with self.assertRaisesRegex(ProbeError, "non-public"):
            self.run_probe()

    def test_fails_bff_redirect_or_spa(self):
        for status in (200, 302, 404):
            self.responses[self.public + "/bff/session"] = (status, "text/html", b"")
            with self.assertRaisesRegex(ProbeError, "BFF"):
                self.run_probe()

    def test_rejects_non_https_public_or_credential_url(self):
        for value in ("http://example.test", "https://user:pass@example.test", "https://example.test/api"):
            with self.assertRaises(ProbeError):
                origin(value, ("https",))
        self.assertEqual(self.public, origin(self.public + "/", ("https",)))


if __name__ == "__main__":
    unittest.main()
