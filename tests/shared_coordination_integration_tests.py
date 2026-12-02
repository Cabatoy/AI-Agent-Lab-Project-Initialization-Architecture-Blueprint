"""Opt-in only: dedicated disposable PostgreSQL database with verified TLS."""

import json
import os
import subprocess
import sys
import threading
import unittest
import uuid

import psycopg
from psycopg import sql
from psycopg.conninfo import conninfo_to_dict, make_conninfo

from tests.shared_coordination_tests import SHARED, SharedTransportFixture, server


@unittest.skipUnless(os.environ.get("HIC_COORDINATION_TEST_DSN"), "isolated PostgreSQL DSN not supplied")
class CrossAgentHandoverTests(SharedTransportFixture, unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        dsn = os.environ["HIC_COORDINATION_TEST_DSN"]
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
    print(json.dumps({'status': error.status}))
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


if __name__ == "__main__":
    unittest.main()
