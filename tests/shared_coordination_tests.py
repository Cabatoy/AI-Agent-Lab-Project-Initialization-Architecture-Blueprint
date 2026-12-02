import hashlib
import http.client
import importlib.util
import io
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
        "-subj", "/CN=isolated-test-ca",
        "-addext", "basicConstraints=critical,CA:TRUE",
        "-addext", "keyUsage=critical,keyCertSign,cRLSign",
        "-keyout", "ca.key", "-out", "ca.crt")
    for name in ("server", "agent-a", "agent-b", "operator", "unknown"):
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

    def raw(self, name, method, path, payload):
        context = ssl.create_default_context(cafile=self.path / "ca.crt")
        context.load_cert_chain(self.path / f"{name}.crt", self.path / f"{name}.key")
        connection = http.client.HTTPSConnection(
            "localhost", self.http.server_port, context=context, timeout=5
        )
        try:
            connection.request(
                method, path, body=json.dumps(payload).encode(),
                headers={"Content-Type": "application/json"},
            )
            response = connection.getresponse()
            return response.status, response.read().decode()
        finally:
            connection.close()


class SharedTransportTests(SharedTransportFixture, unittest.TestCase):
    def test_https_authentication_scope_and_identity(self):
        class FakeConnection:
            def __enter__(self):
                return self

            def __exit__(self, *args):
                return False

        with patch.object(server.psycopg, "connect", return_value=FakeConnection()), \
                patch.object(server, "perform", side_effect=lambda conn, agent, issue, op, data, **kwargs:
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

    def test_unauthorized_recovery_response_omits_lease_material(self):
        lease = "c" * 43
        payload = {"leaseId": lease, "leaseSeconds": 60, "recoveryId": "recovery-1",
                   "evidenceReference": "issue-comment-9"}
        status, body = self.raw("agent-a", "POST", "/v1/tasks/243/recover", payload)
        self.assertEqual(status, 403)
        self.assertEqual(json.loads(body)["error"], "recovery not authorized")
        self.assertNotIn(lease, body)
        self.assertNotIn(server.digest(lease), body)
        with self.assertRaises(adapter.CoordinationError) as error:
            self.client("agent-a").request("POST", 243, "recover", payload)
        self.assertEqual(error.exception.status, 403)
        self.assertNotIn(lease, str(error.exception))
        self.assertNotIn(lease, json.dumps(error.exception.body))

    def test_client_visible_failures_omit_lease_identifier_and_fence(self):
        lease = "d" * 43
        fence = server.digest(lease)

        class FakeConnection:
            def __enter__(self):
                return self

            def __exit__(self, *args):
                return False

        stderr = io.StringIO()
        with patch.object(server.psycopg, "connect", return_value=FakeConnection()), \
                patch.object(server, "perform", side_effect=RuntimeError(lease + fence)), \
                patch.object(server.sys, "stderr", stderr):
            status, body = self.raw(
                "agent-a", "POST", "/v1/tasks/243/claim",
                {"leaseId": lease, "leaseSeconds": 60},
            )
        self.assertEqual(status, 500)
        self.assertEqual(json.loads(body)["error"], "coordination request failed")
        self.assertNotIn(lease, body)
        self.assertNotIn(fence, body)
        self.assertNotIn(lease, stderr.getvalue())
        self.assertNotIn(fence, stderr.getvalue())

        stderr = io.StringIO()
        with patch.object(server.psycopg, "connect", side_effect=server.psycopg.OperationalError(lease + fence)), \
                patch.object(server.sys, "stderr", stderr):
            status, body = self.raw(
                "agent-a", "POST", "/v1/tasks/243/heartbeat",
                {"leaseId": lease, "leaseSeconds": 60},
            )
        self.assertEqual(status, 503)
        self.assertEqual(json.loads(body)["error"], "coordination store unavailable")
        self.assertNotIn(lease, body)
        self.assertNotIn(fence, body)
        self.assertNotIn(lease, stderr.getvalue())
        self.assertNotIn(fence, stderr.getvalue())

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

    def test_released_task_is_not_reported_active(self):
        self.cursor.fetchone.return_value = ("agent-a", server.digest(self.lease),
                                              datetime.now(timezone.utc), "released", None, True)
        result = server.perform(self.connection, "agent-b", 243, "read", None)
        self.assertFalse(result["active"])
        self.assertNotIn(self.lease, json.dumps(result))

    def test_blocked_and_completed_tasks_are_not_reported_active(self):
        for state in ("blocked", "completed"):
            self.cursor.fetchone.return_value = ("agent-a", server.digest(self.lease),
                                                  datetime.now(timezone.utc), state, None, True)
            result = server.perform(self.connection, "agent-b", 243, "read", None)
            self.assertFalse(result["active"])
            self.assertEqual(result["state"], state)

    def test_expired_claim_is_not_reported_active(self):
        self.cursor.fetchone.return_value = ("agent-a", server.digest(self.lease),
                                              datetime.now(timezone.utc), "claimed", None, False)
        result = server.perform(self.connection, "agent-b", 243, "read", None)
        self.assertFalse(result["active"])

    def test_rejection_text_omits_lease_identifier_and_fence(self):
        lease = self.lease
        fence = server.digest(lease)
        blocked = ("agent-a", fence, datetime.now(timezone.utc), "blocked", None, False)
        self.cursor.fetchone.return_value = blocked
        with self.assertRaises(server.Rejected) as error:
            server.perform(self.connection, "agent-b", 243, "claim",
                           {"leaseId": lease, "leaseSeconds": 60})
        self.assertEqual(error.exception.status, 409)
        self.assertNotIn(lease, error.exception.message)
        self.assertNotIn(fence, error.exception.message)
        source = (SHARED / "server.py").read_text(encoding="utf-8")
        for line in source.splitlines():
            if "Rejected(" not in line and "stderr.write" not in line:
                continue
            self.assertNotIn("f\"", line)
            self.assertNotIn("f'", line)
            self.assertNotIn(".format(", line)
            self.assertNotIn("%", line)

    def test_handover_cannot_echo_lease_or_fence(self):
        self.cursor.fetchone.return_value = ("agent-a", server.digest(self.lease),
                                              datetime.now(timezone.utc), "claimed", None, True)
        handover = {"sourceAgentId": "agent-a", "targetRequirements": ["testExecution"],
                    "incompleteWork": ["review"], "blockers": [self.lease],
                    "lastVerifiedHead": "abcdef1"}
        with self.assertRaises(server.Rejected) as error:
            server.perform(self.connection, "agent-a", 243, "handover", {
                "leaseId": self.lease, "eventId": "event-1", "state": "released", "handover": handover,
            })
        self.assertEqual(error.exception.message, "invalid handover")
        self.assertNotIn(self.lease, error.exception.message)

    def test_recovery_requires_explicit_authorization(self):
        with self.assertRaises(server.Rejected) as error:
            server.perform(self.connection, "agent-b", 243, "recover", {
                "leaseId": self.lease, "leaseSeconds": 60, "recoveryId": "recovery-1",
                "evidenceReference": "issue-comment-9",
            })
        self.assertEqual(error.exception.status, 403)
        self.connection.transaction.assert_not_called()

    def test_authorized_recovery_stores_only_the_lease_hash(self):
        expiry = datetime(2026, 12, 2, tzinfo=timezone.utc)
        self.cursor.fetchone.side_effect = [
            ("agent-a", "old-hash", expiry, "blocked", None, False), None, (expiry,),
        ]
        result = server.perform(
            self.connection, "operator-1", 243, "recover",
            {"leaseId": self.lease, "leaseSeconds": 60, "recoveryId": "recovery-1",
             "evidenceReference": "issue-comment-9"},
            authorized_recovery=True,
        )
        encoded = json.dumps(result)
        self.assertEqual(result["state"], "claimed")
        self.assertEqual(result["agentId"], "operator-1")
        self.assertNotIn(self.lease, encoded)
        self.assertNotIn(server.digest(self.lease), encoded)
        calls = self.cursor.execute.call_args_list
        self.assertTrue(any("INSERT INTO coordination_recoveries" in call.args[0] for call in calls))
        self.assertNotIn(self.lease, repr(calls))

    def test_recovery_replay_does_not_extend_an_active_lease(self):
        expiry = datetime(2026, 12, 2, tzinfo=timezone.utc)
        token = server.digest(self.lease)
        current = ("operator-1", token, expiry, "claimed", None, True)
        existing = ("operator-1", 243, token, "issue-comment-9")
        payload = {"leaseId": self.lease, "leaseSeconds": 60, "recoveryId": "recovery-1",
                   "evidenceReference": "issue-comment-9"}
        self.cursor.fetchone.side_effect = [current, existing]
        first = server.perform(self.connection, "operator-1", 243, "recover", payload,
                               authorized_recovery=True)
        self.cursor.execute.reset_mock()
        self.cursor.fetchone.side_effect = [current, existing]
        repeated = server.perform(
            self.connection, "operator-1", 243, "recover", {**payload, "leaseSeconds": 120},
            authorized_recovery=True,
        )
        self.assertEqual(repeated, first)
        self.assertFalse(any("UPDATE coordination_tasks" in call.args[0]
                             for call in self.cursor.execute.call_args_list))

    def test_completed_task_cannot_be_recovered(self):
        expiry = datetime(2026, 12, 2, tzinfo=timezone.utc)
        self.cursor.fetchone.side_effect = [
            ("agent-a", "old-hash", expiry, "completed", None, True), None,
        ]
        with self.assertRaises(server.Rejected) as error:
            server.perform(
                self.connection, "operator-1", 243, "recover",
                {"leaseId": self.lease, "leaseSeconds": 60, "recoveryId": "recovery-2",
                 "evidenceReference": "approved-recovery"},
                authorized_recovery=True,
            )
        self.assertEqual(error.exception.message, "task is terminal")
        self.assertNotIn(self.lease, error.exception.message)

    def test_evidence_reference_must_stay_redacted(self):
        server.validate_evidence("issue-comment-9")
        server.validate_evidence("https://github.com/Cabatoy/recovery/1")
        for value in ("short", "has space", "contains=pair", "my-password-reset", "bearer-value", "a" * 300):
            with self.assertRaises(server.Rejected) as error:
                server.validate_evidence(value)
            self.assertEqual(error.exception.status, 400)
            self.assertNotIn(value, error.exception.message)


class PrincipalConfigurationTests(unittest.TestCase):
    def test_recovery_grant_is_optional_and_boolean(self):
        fingerprint = "ab" * 32
        base = {"agentId": "agent-a", "issues": [243]}
        parsed = server.parse_principals({fingerprint: base})
        self.assertNotIn("recoverBlocked", parsed[fingerprint])
        granted = server.parse_principals({fingerprint: {**base, "recoverBlocked": True}})
        self.assertIs(granted[fingerprint]["recoverBlocked"], True)
        denied = server.parse_principals({fingerprint: {**base, "recoverBlocked": False}})
        self.assertIs(denied[fingerprint]["recoverBlocked"], False)
        with self.assertRaises(ValueError):
            server.parse_principals({fingerprint: {**base, "recoverBlocked": "yes"}})
        with self.assertRaises(ValueError):
            server.validate_database_dsn("dbname=hic_coord_test_local")
        server.validate_database_dsn(
            "host=127.0.0.1 dbname=hic_coord_test_local sslmode=verify-full sslrootcert=/tmp/ca.crt"
        )


if __name__ == "__main__":
    unittest.main()
