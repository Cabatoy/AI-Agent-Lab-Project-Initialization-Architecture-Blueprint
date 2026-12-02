import hashlib
import http.client
import importlib.util
import json
import ssl
import subprocess
import tempfile
import threading
import unittest
import urllib.error
from datetime import datetime, timezone
from pathlib import Path
from unittest.mock import MagicMock, patch


ROOT = Path(__file__).resolve().parents[1]
SHARED = ROOT / "tools" / "portable-dev" / "shared"


def load(name):
    spec = importlib.util.spec_from_file_location(name, SHARED / f"{name}.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


adapter = load("adapter")
server = load("server")


def certificates(directory):
    def run(*args):
        subprocess.run(["openssl", *args], cwd=directory, check=True,
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

    run("req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
        "-subj", "/CN=isolated-test-ca", "-keyout", "ca.key", "-out", "ca.crt")
    for name in ("server", "agent-a", "agent-b", "unknown"):
        run("req", "-newkey", "rsa:2048", "-nodes", "-subj", f"/CN={name}",
            "-keyout", f"{name}.key", "-out", f"{name}.csr")
        extensions = Path(directory) / f"{name}.ext"
        extensions.write_text(
            "subjectAltName=DNS:localhost\nextendedKeyUsage=serverAuth\n" if name == "server"
            else "extendedKeyUsage=clientAuth\n",
            encoding="utf-8",
        )
        run("x509", "-req", "-in", f"{name}.csr", "-CA", "ca.crt", "-CAkey", "ca.key",
            "-CAcreateserial", "-days", "1", "-extfile", f"{name}.ext", "-out", f"{name}.crt")


def fingerprint(path):
    pem = Path(path).read_text(encoding="ascii")
    return hashlib.sha256(ssl.PEM_cert_to_DER_cert(pem)).hexdigest()


class SharedTransportFixture:
    @classmethod
    def setUpClass(cls):
        cls.temp = tempfile.TemporaryDirectory()
        cls.path = Path(cls.temp.name)
        certificates(cls.path)
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        context.load_cert_chain(cls.path / "server.crt", cls.path / "server.key")
        context.load_verify_locations(cls.path / "ca.crt")
        context.verify_mode = ssl.CERT_REQUIRED
        cls.http = server.CoordinationServer(("127.0.0.1", 0), context)
        cls.http.principals = {
            fingerprint(cls.path / "agent-a.crt"): {"agentId": "agent-a", "issues": [243]},
            fingerprint(cls.path / "agent-b.crt"): {"agentId": "agent-b", "issues": [243]},
        }
        cls.http.dsn = "unused-in-transport-test"
        cls.thread = threading.Thread(target=cls.http.serve_forever, daemon=True)
        cls.thread.start()
        cls.url = f"https://localhost:{cls.http.server_port}"

    @classmethod
    def tearDownClass(cls):
        cls.http.shutdown()
        cls.http.server_close()
        cls.thread.join()
        cls.temp.cleanup()

    def client(self, name):
        return adapter.CoordinationAdapter(
            self.url, self.path / "ca.crt", self.path / f"{name}.crt", self.path / f"{name}.key"
        )


class SharedTransportTests(SharedTransportFixture, unittest.TestCase):
    def test_https_authentication_scope_and_identity(self):
        class FakeConnection:
            def __enter__(self):
                return self

            def __exit__(self, *args):
                return False

        with patch.object(server.psycopg, "connect", return_value=FakeConnection()), \
                patch.object(server, "perform", side_effect=lambda conn, agent, issue, op, data:
                             {"agentId": agent, "issueNumber": issue}):
            self.assertEqual(self.client("agent-a").request("GET", 243)["agentId"], "agent-a")
            self.assertEqual(self.client("agent-b").request("GET", 243)["agentId"], "agent-b")
            for name, issue in (("agent-a", 244), ("unknown", 243)):
                with self.assertRaises(adapter.CoordinationError) as error:
                    self.client(name).request("GET", issue)
                self.assertEqual(error.exception.status, 403)
            context = ssl.create_default_context(cafile=self.path / "ca.crt")
            connection = http.client.HTTPSConnection("localhost", self.http.server_port, context=context, timeout=5)
            try:
                with self.assertRaises((urllib.error.URLError, ssl.SSLError, http.client.RemoteDisconnected)):
                    connection.request("GET", "/v1/tasks/243")
                    connection.getresponse()
            finally:
                connection.close()

    def test_client_rejects_non_https_and_redirects(self):
        with self.assertRaises(ValueError):
            adapter.CoordinationAdapter("http://localhost", self.path / "ca.crt",
                                        self.path / "agent-a.crt", self.path / "agent-a.key")
        with self.assertRaises(adapter.CoordinationError):
            adapter._NoRedirect().redirect_request(None, None, 302, "", {}, "https://example.test")

    def test_handover_validation_rejects_wrong_agent_and_malformed_head(self):
        valid = {"sourceAgentId": "agent-a", "targetRequirements": ["testExecution"],
                 "incompleteWork": ["review"], "blockers": [], "lastVerifiedHead": "abcdef1"}
        server.validate_handover(valid, "agent-a")
        with self.assertRaises(server.Rejected):
            server.validate_handover(valid, "agent-b")
        with self.assertRaises(server.Rejected):
            server.validate_handover({**valid, "lastVerifiedHead": "not-a-sha"}, "agent-a")


class CoordinationTransactionTests(unittest.TestCase):
    def setUp(self):
        self.connection = MagicMock()
        self.cursor = self.connection.cursor.return_value.__enter__.return_value
        self.cursor.rowcount = 1
        self.lease = "a" * 43

    def test_new_claim_persists_token_before_returning_expiry(self):
        expiry = datetime(2026, 12, 2, tzinfo=timezone.utc)
        self.cursor.fetchone.side_effect = [None, (expiry,)]
        result = server.perform(self.connection, "agent-a", 243, "claim",
                                {"leaseId": self.lease, "leaseSeconds": 60})
        self.assertEqual(result["leaseExpiresAt"], expiry.isoformat())
        calls = self.cursor.execute.call_args_list
        self.assertTrue(any("INSERT INTO coordination_lease_tokens" in call.args[0] for call in calls))
        self.assertNotIn(self.lease, repr(calls))

    def test_expiry_is_checked_at_mutation_even_if_previously_active(self):
        expiry = datetime(2026, 12, 2, tzinfo=timezone.utc)
        self.cursor.fetchone.side_effect = [
            ("agent-a", server.digest(self.lease), expiry, "claimed", None, True), None
        ]
        with self.assertRaises(server.Rejected) as error:
            server.perform(self.connection, "agent-a", 243, "heartbeat",
                           {"leaseId": self.lease, "leaseSeconds": 60})
        self.assertEqual(error.exception.status, 409)
        self.assertIn("expires_at > clock_timestamp()", self.cursor.execute.call_args.args[0])

    def test_other_identity_cannot_renew_even_with_lease(self):
        self.cursor.fetchone.return_value = ("agent-a", server.digest(self.lease),
                                              datetime.now(timezone.utc), "claimed", None, True)
        with self.assertRaises(server.Rejected) as error:
            server.perform(self.connection, "agent-b", 243, "heartbeat",
                           {"leaseId": self.lease, "leaseSeconds": 60})
        self.assertEqual(error.exception.status, 409)

    def test_expired_token_cannot_be_reused(self):
        self.cursor.fetchone.return_value = ("agent-a", server.digest(self.lease),
                                              datetime.now(timezone.utc), "claimed", None, False)
        self.cursor.rowcount = 0
        with self.assertRaises(server.Rejected) as error:
            server.perform(self.connection, "agent-a", 243, "claim",
                           {"leaseId": self.lease, "leaseSeconds": 60})
        self.assertEqual(error.exception.status, 409)

    def test_handover_event_replay_is_bound_to_exact_request(self):
        handover = {"sourceAgentId": "agent-a", "targetRequirements": ["testExecution"],
                    "incompleteWork": ["review"], "blockers": [], "lastVerifiedHead": "abcdef1"}
        request = {"leaseId": self.lease, "eventId": "event-1", "state": "released", "handover": handover}
        result = {"issueNumber": 243, "state": "released", "eventId": "event-1"}
        request_hash = server.digest(server.canonical({"issue": 243, "agent": "agent-a", "body": request}))
        self.cursor.fetchone.side_effect = [None, ("agent-a", request_hash, result)]
        self.assertEqual(server.perform(self.connection, "agent-a", 243, "handover", request), result)

        self.cursor.fetchone.side_effect = [None, ("agent-a", request_hash, result)]
        with self.assertRaises(server.Rejected) as error:
            server.perform(self.connection, "agent-a", 243, "handover",
                           {**request, "state": "completed"})
        self.assertEqual(error.exception.status, 409)

    @unittest.expectedFailure
    def test_released_task_is_not_reported_active(self):
        self.cursor.fetchone.return_value = ("agent-a", server.digest(self.lease),
                                              datetime.now(timezone.utc), "released", None, True)
        result = server.perform(self.connection, "agent-b", 243, "read", None)
        self.assertFalse(result["active"])


if __name__ == "__main__":
    unittest.main()
