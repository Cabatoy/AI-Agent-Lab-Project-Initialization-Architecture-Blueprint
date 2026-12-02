"""Opt-in only: dedicated disposable PostgreSQL database with verified TLS."""

import json
import os
import subprocess
import sys
import threading
import time
import unittest
import uuid

import psycopg
from psycopg import sql
from psycopg.conninfo import conninfo_to_dict, make_conninfo

from tests.shared_coordination_tests import SHARED, SharedTransportFixture, adapter, fingerprint, server


def _integration_requested():
    return bool(os.environ.get("HIC_COORDINATION_TEST_DSN")) or os.environ.get("HIC_COORDINATION_TEST_REQUIRED") == "1"


@unittest.skipUnless(_integration_requested(), "isolated PostgreSQL DSN not supplied")
class CrossAgentHandoverTests(SharedTransportFixture, unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        dsn = os.environ.get("HIC_COORDINATION_TEST_DSN")
        if not dsn:
            raise RuntimeError("isolated PostgreSQL DSN is required")
        options = conninfo_to_dict(dsn)
        if not options.get("dbname", "").startswith("hic_coord_test_"):
            raise RuntimeError("test database name must start with hic_coord_test_")
        if options.get("sslmode") != "verify-full" or not options.get("sslrootcert"):
            raise RuntimeError("test PostgreSQL requires verified TLS")
        cls.schema = "coord_test_" + uuid.uuid4().hex
        cls.base_dsn = dsn
        with psycopg.connect(dsn, autocommit=True) as connection:
            connection.execute(sql.SQL("CREATE SCHEMA {}").format(sql.Identifier(cls.schema)))
        cls.test_dsn = make_conninfo(dsn, options=f"-csearch_path={cls.schema}")
        try:
            with psycopg.connect(cls.test_dsn, autocommit=True) as connection:
                connection.execute((SHARED / "schema.sql").read_text(encoding="utf-8"))
            super().setUpClass()
            cls.http.dsn = cls.test_dsn
            cls.http.principals[fingerprint(cls.path / "operator.crt")] = {
                "agentId": "operator-1",
                "issues": [243],
                "recoverBlocked": True,
            }
        except BaseException:
            with psycopg.connect(dsn, autocommit=True) as connection:
                connection.execute(sql.SQL("DROP SCHEMA {} CASCADE").format(sql.Identifier(cls.schema)))
            raise

    @classmethod
    def tearDownClass(cls):
        try:
            super().tearDownClass()
        finally:
            with psycopg.connect(cls.base_dsn, autocommit=True) as connection:
                connection.execute(sql.SQL("DROP SCHEMA {} CASCADE").format(sql.Identifier(cls.schema)))

    def setUp(self):
        with psycopg.connect(self.test_dsn, autocommit=True) as connection:
            connection.execute(
                "TRUNCATE coordination_tasks, coordination_lease_tokens, "
                "coordination_events, coordination_recoveries"
            )

    def agent_a(self, method, operation, payload=None):
        code = """
import importlib.util, json, sys
spec = importlib.util.spec_from_file_location('adapter', sys.argv[1])
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)
client = module.CoordinationAdapter(*sys.argv[2:6])
body = json.load(sys.stdin)
try:
    result = client.request(body['method'], 243, body['operation'], body['payload'])
    print(json.dumps({'status': 200, 'body': result}))
except module.CoordinationError as error:
    print(json.dumps({'status': error.status, 'body': error.body}))
"""
        result = subprocess.run(
            [sys.executable, "-c", code, str(SHARED / "adapter.py"), self.url,
             str(self.path / "ca.crt"), str(self.path / "agent-a.crt"), str(self.path / "agent-a.key")],
            input=json.dumps({"method": method, "operation": operation, "payload": payload}),
            text=True, capture_output=True, check=True, timeout=15,
        )
        return json.loads(result.stdout)

    def agent_b(self, method, operation, payload=None):
        command = ["curl", "--silent", "--show-error", "--noproxy", "*", "--cacert", str(self.path / "ca.crt"),
                   "--cert", str(self.path / "agent-b.crt"), "--key", str(self.path / "agent-b.key"),
                   "--request", method, "--header", "Content-Type: application/json",
                   "--write-out", "\n%{http_code}", self.url + "/v1/tasks/243" + ("/" + operation if operation else "")]
        if payload is not None:
            command.extend(["--data-binary", "@-"])
        result = subprocess.run(command, input=json.dumps(payload) if payload is not None else "",
                                text=True, capture_output=True, check=True, timeout=15)
        body, status = result.stdout.rsplit("\n", 1)
        return {"status": int(status), "body": json.loads(body)}

    def test_independent_clients_handover_and_restart(self):
        lease_a = "a" * 43
        lease_b = "b" * 43
        handover = {"sourceAgentId": "agent-a", "targetRequirements": ["testExecution"],
                    "incompleteWork": ["inspect the PR"], "blockers": [],
                    "lastVerifiedHead": "abcdef1"}
        release = {"leaseId": lease_a, "eventId": "handover-243", "state": "released", "handover": handover}
        self.assertEqual(self.agent_a("POST", "claim", {"leaseId": lease_a, "leaseSeconds": 60})["status"], 200)
        self.assertEqual(self.agent_b("POST", "claim", {"leaseId": lease_b, "leaseSeconds": 60})["status"], 409)
        self.assertEqual(self.agent_a("POST", "handover", release)["status"], 200)
        self.assertEqual(self.agent_a("POST", "handover", release)["status"], 200)
        released = self.agent_b("GET", "")["body"]
        self.assertEqual(released["handover"], handover)
        self.assertFalse(released["active"])
        self.assertEqual(self.agent_b("POST", "claim", {"leaseId": lease_b, "leaseSeconds": 60})["status"], 200)
        self.assertEqual(self.agent_a("POST", "heartbeat", {"leaseId": lease_a, "leaseSeconds": 60})["status"], 409)
        self.http.shutdown()
        self.thread.join()
        context, principals = self.http.context, self.http.principals
        self.http.server_close()
        self.__class__.http = server.CoordinationServer(("127.0.0.1", 0), context)
        self.http.principals = principals
        self.http.dsn = self.test_dsn
        self.__class__.url = f"https://localhost:{self.http.server_port}"
        self.__class__.thread = threading.Thread(target=self.http.serve_forever, daemon=True)
        self.__class__.thread.start()
        current = self.agent_b("GET", "")
        self.assertEqual(current["body"]["agentId"], "agent-b")
        self.assertEqual(current["body"]["handover"], handover)

    def test_terminal_states_are_inactive_and_event_payload_is_bound(self):
        lease = "c" * 43
        handover = {"sourceAgentId": "agent-a", "targetRequirements": ["testExecution"],
                    "incompleteWork": ["inspect the PR"], "blockers": [],
                    "lastVerifiedHead": "abcdef1"}
        blocked = {"leaseId": lease, "eventId": "event-blocked", "state": "blocked", "handover": handover}
        self.assertEqual(self.agent_a("POST", "claim", {"leaseId": lease, "leaseSeconds": 60})["status"], 200)
        self.assertEqual(self.agent_a("POST", "handover", blocked)["status"], 200)
        viewed = self.agent_b("GET", "")["body"]
        self.assertEqual(viewed["state"], "blocked")
        self.assertFalse(viewed["active"])
        self.assertNotIn(lease, json.dumps(viewed))
        changed = {**blocked, "state": "completed"}
        rejected = self.agent_a("POST", "handover", changed)
        self.assertEqual(rejected["status"], 409)
        self.assertNotIn(lease, json.dumps(rejected))
        self.assertNotIn(server.digest(lease), json.dumps(rejected))
        self.assertEqual(self.agent_b("GET", "")["body"]["state"], "blocked")

    def test_stale_owner_is_rejected_without_echoing_the_lease(self):
        lease_a = "d" * 43
        lease_b = "e" * 43
        self.assertEqual(self.agent_a("POST", "claim", {"leaseId": lease_a, "leaseSeconds": 60})["status"], 200)
        stale = self.agent_b("POST", "heartbeat", {"leaseId": lease_a, "leaseSeconds": 60})
        competing = self.agent_b("POST", "claim", {"leaseId": lease_b, "leaseSeconds": 60})
        for result in (stale, competing):
            self.assertEqual(result["status"], 409)
            encoded = json.dumps(result)
            self.assertNotIn(lease_a, encoded)
            self.assertNotIn(lease_b, encoded)
            self.assertNotIn(server.digest(lease_a), encoded)
            self.assertNotIn(server.digest(lease_b), encoded)
        with psycopg.connect(self.test_dsn) as connection:
            stored = connection.execute(
                "SELECT lease_hash FROM coordination_tasks WHERE issue_number = 243"
            ).fetchone()[0]
        self.assertEqual(stored, server.digest(lease_a))

    def test_second_client_takes_over_after_lease_expiry(self):
        lease_a = "f" * 43
        lease_b = "g" * 43
        self.assertEqual(self.agent_a("POST", "claim", {"leaseId": lease_a, "leaseSeconds": 1})["status"], 200)
        deadline = time.time() + 8
        expired = None
        while time.time() < deadline:
            expired = self.agent_b("GET", "")
            if expired["body"].get("active") is False and expired["body"].get("state") == "claimed":
                break
            time.sleep(0.25)
        else:
            self.fail("lease did not expire")
        taken = self.agent_b("POST", "claim", {"leaseId": lease_b, "leaseSeconds": 60})
        self.assertEqual(taken["status"], 200)
        self.assertEqual(taken["body"]["agentId"], "agent-b")
        self.assertNotIn(lease_b, json.dumps(taken))
        rejected = self.agent_a("POST", "heartbeat", {"leaseId": lease_a, "leaseSeconds": 60})
        reused = self.agent_a("POST", "claim", {"leaseId": lease_a, "leaseSeconds": 60})
        for result in (rejected, reused):
            self.assertEqual(result["status"], 409)
            encoded = json.dumps(result)
            self.assertNotIn(lease_a, encoded)
            self.assertNotIn(server.digest(lease_a), encoded)
        with psycopg.connect(self.test_dsn) as connection:
            stored = connection.execute(
                "SELECT agent_id, lease_hash FROM coordination_tasks WHERE issue_number = 243"
            ).fetchone()
        self.assertEqual(stored[0], "agent-b")
        self.assertEqual(stored[1], server.digest(lease_b))

    def test_concurrent_claims_allow_only_one_winner(self):
        barrier = threading.Barrier(2)
        outcomes = []
        outcomes_lock = threading.Lock()

        def attempt(name, lease):
            barrier.wait()
            try:
                self.client(name).request("POST", 243, "claim", {"leaseId": lease, "leaseSeconds": 30})
                status = 200
            except adapter.CoordinationError as error:
                status = error.status
                self.assertNotIn(lease, str(error))
                self.assertNotIn(lease, json.dumps(error.body))
            with outcomes_lock:
                outcomes.append(status)

        threads = [
            threading.Thread(target=attempt, args=("agent-a", "h" * 43)),
            threading.Thread(target=attempt, args=("agent-b", "i" * 43)),
        ]
        for thread in threads:
            thread.start()
        for thread in threads:
            thread.join()
        self.assertEqual(sorted(outcomes), [200, 409])

    def test_only_authorized_principal_can_recover_a_blocked_task(self):
        lease_a = "j" * 43
        lease_b = "k" * 43
        handover = {"sourceAgentId": "agent-a", "targetRequirements": ["testExecution"],
                    "incompleteWork": ["recovery review"], "blockers": ["needs operator"],
                    "lastVerifiedHead": "abcdef1"}
        blocked = {"leaseId": lease_a, "eventId": "event-recover", "state": "blocked", "handover": handover}
        recovery = {"leaseId": lease_b, "leaseSeconds": 60, "recoveryId": "recovery-243",
                    "evidenceReference": "issue-comment-9"}
        self.assertEqual(self.agent_a("POST", "claim", {"leaseId": lease_a, "leaseSeconds": 60})["status"], 200)
        self.assertEqual(self.agent_a("POST", "handover", blocked)["status"], 200)
        denied = self.agent_b("POST", "recover", recovery)
        self.assertEqual(denied["status"], 403)
        self.assertNotIn(lease_b, json.dumps(denied))
        ordinary = self.agent_b("POST", "claim", {"leaseId": lease_b, "leaseSeconds": 60})
        self.assertEqual(ordinary["status"], 409)
        recovered = self.client("operator").request("POST", 243, "recover", recovery)
        self.assertEqual(recovered["state"], "claimed")
        self.assertEqual(recovered["agentId"], "operator-1")
        self.assertNotIn(lease_b, json.dumps(recovered))
        self.assertNotIn(server.digest(lease_b), json.dumps(recovered))
        replay = self.client("operator").request("POST", 243, "recover", {**recovery, "leaseSeconds": 30})
        self.assertEqual(replay["leaseExpiresAt"], recovered["leaseExpiresAt"])
        stale = self.agent_a("POST", "heartbeat", {"leaseId": lease_a, "leaseSeconds": 60})
        self.assertEqual(stale["status"], 409)
        self.assertNotIn(lease_a, json.dumps(stale))
        with psycopg.connect(self.test_dsn) as connection:
            stored = connection.execute(
                "SELECT agent_id, lease_hash, evidence_reference FROM coordination_recoveries"
            ).fetchone()
        self.assertEqual(stored[0], "operator-1")
        self.assertEqual(stored[1], server.digest(lease_b))
        self.assertEqual(stored[2], "issue-comment-9")
        self.assertNotEqual(stored[1], lease_b)
        mismatched = None
        try:
            self.client("operator").request("POST", 243, "recover", {
                **recovery, "evidenceReference": "approved-recovery",
            })
        except adapter.CoordinationError as error:
            mismatched = error
        self.assertIsNotNone(mismatched)
        self.assertEqual(mismatched.status, 409)
        self.assertNotIn(lease_b, str(mismatched))
        completed_lease = "m" * 43
        self.client("operator").request("POST", 243, "handover", {
            "leaseId": lease_b,
            "eventId": "event-complete",
            "state": "completed",
            "handover": {**handover, "sourceAgentId": "operator-1"},
        })
        try:
            self.client("operator").request("POST", 243, "recover", {
                "leaseId": completed_lease, "leaseSeconds": 60, "recoveryId": "recovery-completed",
                "evidenceReference": "approved-recovery",
            })
            self.fail("completed task was recovered")
        except adapter.CoordinationError as error:
            self.assertEqual(error.status, 409)
            self.assertNotIn(completed_lease, json.dumps(error.body))
        final = self.client("agent-b").request("GET", 243)
        self.assertEqual(final["state"], "completed")
        self.assertFalse(final["active"])


if __name__ == "__main__":
    unittest.main()
