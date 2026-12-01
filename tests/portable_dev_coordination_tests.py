import importlib.util
import sqlite3
import sys
import tempfile
import unittest
from datetime import datetime, timezone
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
MODULE_PATH = ROOT / "tools" / "portable-dev" / "coordination.py"
SPEC = importlib.util.spec_from_file_location("portable_dev_coordination", MODULE_PATH)
MODULE = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = MODULE
SPEC.loader.exec_module(MODULE)


UTC = timezone.utc


class PortableDevelopmentCoordinationTests(unittest.TestCase):
    def test_competing_claim_is_rejected_and_expired_claim_can_be_reassigned(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "coordination.sqlite"
            coordinator = MODULE.TaskCoordinator(path)
            now = datetime(2026, 12, 1, 20, 0, tzinfo=UTC)
            coordinator.claim(243, "agent-a", "lease-a", 30, now=now)

            with self.assertRaises(MODULE.ClaimConflict):
                coordinator.claim(243, "agent-b", "lease-b", 30, now=now)

            reassigned = coordinator.claim(
                243,
                "agent-b",
                "lease-b",
                30,
                now=datetime(2026, 12, 1, 20, 1, tzinfo=UTC),
            )
            self.assertEqual(reassigned.agent_id, "agent-b")
            coordinator.close()

    def test_heartbeat_and_release_require_the_current_lease(self):
        with tempfile.TemporaryDirectory() as directory:
            coordinator = MODULE.TaskCoordinator(Path(directory) / "coordination.sqlite")
            now = datetime(2026, 12, 1, 20, 0, tzinfo=UTC)
            coordinator.claim(242, "agent-a", "lease-a", 30, now=now)

            with self.assertRaises(MODULE.InvalidClaim):
                coordinator.heartbeat(242, "wrong-lease", 30, now=now)

            heartbeat = coordinator.heartbeat(242, "lease-a", 30, now=now)
            self.assertGreater(heartbeat.lease_expires_at, now)
            coordinator.release(242, "lease-a", "completed")

            with self.assertRaises(MODULE.InvalidClaim):
                coordinator.release(242, "lease-a")
            coordinator.close()

    def test_duplicate_events_are_idempotent(self):
        with tempfile.TemporaryDirectory() as directory:
            coordinator = MODULE.TaskCoordinator(Path(directory) / "coordination.sqlite")
            payload = {"type": "ci.completed", "head": "f3be058"}
            self.assertTrue(coordinator.record_event("event-1", payload, 243))
            self.assertFalse(coordinator.record_event("event-1", payload, 243))
            coordinator.close()

    def test_claim_survives_process_restart(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "coordination.sqlite"
            first = MODULE.TaskCoordinator(path)
            now = datetime(2026, 12, 1, 20, 0, tzinfo=UTC)
            first.claim(243, "agent-a", "lease-a", 30, now=now)
            first.close()

            second = MODULE.TaskCoordinator(path)
            with self.assertRaises(MODULE.ClaimConflict):
                second.claim(243, "agent-b", "lease-b", 30, now=now)
            second.close()

    def test_database_uses_only_local_sqlite_state(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "coordination.sqlite"
            coordinator = MODULE.TaskCoordinator(path)
            coordinator.close()
            connection = sqlite3.connect(path)
            tables = {
                row[0]
                for row in connection.execute(
                    "SELECT name FROM sqlite_master WHERE type = 'table'"
                )
            }
            connection.close()
            self.assertEqual(tables, {"task_claims", "development_events"})


if __name__ == "__main__":
    unittest.main()
