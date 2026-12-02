import contextlib
import hashlib
import importlib.util
import io
import logging
import sqlite3
import sys
import tempfile
import threading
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
            with self.assertRaises(MODULE.ClaimConflict):
                coordinator.claim(243, "agent-a", "lease-a", 30, now=now)
            with self.assertRaises(MODULE.InvalidClaim):
                coordinator.claim(
                    243,
                    "agent-a",
                    "lease-a",
                    30,
                    now=datetime(2026, 12, 1, 20, 2, tzinfo=UTC),
                )
            with self.assertRaises(MODULE.InvalidClaim):
                coordinator.heartbeat(
                    243,
                    "lease-a",
                    30,
                    now=datetime(2026, 12, 1, 20, 1, tzinfo=UTC),
                )
            with self.assertRaises(MODULE.InvalidClaim):
                coordinator.release(
                    243,
                    "lease-a",
                    now=datetime(2026, 12, 1, 20, 1, tzinfo=UTC),
                )
            coordinator.close()

    def test_claim_renewal_requires_matching_agent_and_token(self):
        with tempfile.TemporaryDirectory() as directory:
            coordinator = MODULE.TaskCoordinator(Path(directory) / "coordination.sqlite")
            now = datetime(2026, 12, 1, 20, 0, tzinfo=UTC)
            coordinator.claim(242, "agent-a", "lease-a", 30, now=now)

            renewed = coordinator.claim(242, "agent-a", "lease-a", 60, now=now)
            self.assertEqual(renewed.lease_expires_at, datetime(2026, 12, 1, 20, 1, tzinfo=UTC))
            with self.assertRaises(MODULE.ClaimConflict):
                coordinator.claim(242, "agent-b", "lease-a", 30, now=now)
            with self.assertRaises(MODULE.ClaimConflict):
                coordinator.claim(242, "agent-a", "lease-b", 30, now=now)
            coordinator.close()

    def test_heartbeat_and_release_require_an_unexpired_current_lease(self):
        with tempfile.TemporaryDirectory() as directory:
            coordinator = MODULE.TaskCoordinator(Path(directory) / "coordination.sqlite")
            now = datetime(2026, 12, 1, 20, 0, tzinfo=UTC)
            coordinator.claim(242, "agent-a", "lease-a", 30, now=now)

            with self.assertRaises(MODULE.InvalidClaim):
                coordinator.heartbeat(242, "wrong-lease", 30, now=now)

            heartbeat = coordinator.heartbeat(242, "lease-a", 60, now=now)
            self.assertGreater(heartbeat.lease_expires_at, now)
            with self.assertRaises(ValueError):
                coordinator.heartbeat(242, "lease-a", 0, now=now)
            coordinator.release(
                242,
                "lease-a",
                "completed",
                now=datetime(2026, 12, 1, 20, 0, 59, tzinfo=UTC),
            )

            with self.assertRaises(MODULE.InvalidClaim):
                coordinator.release(242, "lease-a")
            coordinator.close()

    def test_expired_lease_cannot_be_renewed_or_released(self):
        with tempfile.TemporaryDirectory() as directory:
            coordinator = MODULE.TaskCoordinator(Path(directory) / "coordination.sqlite")
            now = datetime(2026, 12, 1, 20, 0, tzinfo=UTC)
            coordinator.claim(242, "agent-a", "lease-a", 30, now=now)
            expired_at = datetime(2026, 12, 1, 20, 0, 30, tzinfo=UTC)

            with self.assertRaises(MODULE.InvalidClaim):
                coordinator.heartbeat(242, "lease-a", 30, now=expired_at)
            with self.assertRaises(MODULE.InvalidClaim):
                coordinator.release(242, "lease-a", "completed", now=expired_at)

            reassigned = coordinator.claim(
                242,
                "agent-b",
                "lease-b",
                30,
                now=expired_at,
            )
            self.assertEqual(reassigned.agent_id, "agent-b")
            coordinator.close()

    def test_released_tasks_reopen_with_new_tokens_but_terminal_tasks_do_not(self):
        with tempfile.TemporaryDirectory() as directory:
            coordinator = MODULE.TaskCoordinator(Path(directory) / "coordination.sqlite")
            now = datetime(2026, 12, 1, 20, 0, tzinfo=UTC)
            coordinator.claim(242, "agent-a", "lease-a", 30, now=now)
            coordinator.release(242, "lease-a", "released", now=now)

            reopened = coordinator.claim(242, "agent-b", "lease-b", 30, now=now)
            self.assertEqual(reopened.agent_id, "agent-b")
            coordinator.release(242, "lease-b", "completed", now=now)
            with self.assertRaises(MODULE.TerminalTask):
                coordinator.claim(242, "agent-c", "lease-c", 30, now=now)
            coordinator.claim(243, "agent-a", "lease-d", 30, now=now)
            coordinator.release(243, "lease-d", "blocked", now=now)
            with self.assertRaises(MODULE.TerminalTask):
                coordinator.claim(243, "agent-b", "lease-e", 30, now=now)
            coordinator.close()

    def test_only_blocked_tasks_reopen_with_recorded_recovery_and_fresh_lease(self):
        with tempfile.TemporaryDirectory() as directory:
            coordinator = MODULE.TaskCoordinator(Path(directory) / "coordination.sqlite")
            now = datetime(2026, 12, 1, 20, 0, tzinfo=UTC)
            coordinator.claim(243, "agent-a", "lease-a", 30, now=now)
            coordinator.release(243, "lease-a", "blocked", now=now)

            recovered = coordinator.reopen_blocked(
                243,
                "agent-b",
                "lease-b",
                60,
                "recovery-1",
                "https://github.com/Cabatoy/recovery/1",
                now=now,
            )
            self.assertEqual(recovered.agent_id, "agent-b")
            self.assertEqual(recovered.lease_id, "lease-b")
            self.assertEqual(recovered.lease_expires_at, datetime(2026, 12, 1, 20, 1, tzinfo=UTC))
            with self.assertRaises(MODULE.InvalidClaim):
                coordinator.heartbeat(243, "lease-a", 30, now=now)
            with self.assertRaises(MODULE.InvalidClaim):
                coordinator.release(243, "lease-a", "completed", now=now)
            with self.assertRaises(MODULE.InvalidClaim):
                coordinator.claim(244, "agent-c", "lease-a", 30, now=now)
            coordinator.close()

    def test_recovery_is_idempotent_only_while_its_new_lease_is_active(self):
        with tempfile.TemporaryDirectory() as directory:
            coordinator = MODULE.TaskCoordinator(Path(directory) / "coordination.sqlite")
            now = datetime(2026, 12, 1, 20, 0, tzinfo=UTC)
            coordinator.claim(243, "agent-a", "lease-a", 30, now=now)
            coordinator.release(243, "lease-a", "blocked", now=now)

            first = coordinator.reopen_blocked(
                243, "agent-b", "lease-b", 30, "recovery-1", "issue-comment-9", now=now
            )
            repeated = coordinator.reopen_blocked(
                243, "agent-b", "lease-b", 120, "recovery-1", "issue-comment-9", now=now
            )
            self.assertEqual(repeated, first)
            with self.assertRaises(MODULE.InvalidClaim):
                coordinator.reopen_blocked(
                    243, "agent-c", "lease-c", 30, "recovery-1", "issue-comment-9", now=now
                )
            coordinator.release(243, "lease-b", "released", now=now)
            with self.assertRaises(MODULE.InvalidClaim):
                coordinator.reopen_blocked(
                    243, "agent-b", "lease-b", 30, "recovery-1", "issue-comment-9", now=now
                )
            coordinator.close()

    def test_completed_and_unblocked_tasks_cannot_use_recovery_path(self):
        with tempfile.TemporaryDirectory() as directory:
            coordinator = MODULE.TaskCoordinator(Path(directory) / "coordination.sqlite")
            now = datetime(2026, 12, 1, 20, 0, tzinfo=UTC)
            coordinator.claim(242, "agent-a", "lease-a", 30, now=now)
            coordinator.release(242, "lease-a", "completed", now=now)
            with self.assertRaises(MODULE.TerminalTask):
                coordinator.reopen_blocked(
                    242, "agent-b", "lease-b", 30, "recovery-1", "approved-recovery", now=now
                )
            with self.assertRaises(MODULE.InvalidClaim):
                coordinator.reopen_blocked(
                    243, "agent-b", "lease-c", 30, "recovery-2", "approved-recovery", now=now
                )
            with self.assertRaises(ValueError):
                coordinator.reopen_blocked(
                    242, "agent-b", "lease-d", 30, "recovery-3", "", now=now
                )
            coordinator.close()

    def test_competing_connections_allow_only_one_claim(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "coordination.sqlite"
            setup = MODULE.TaskCoordinator(path)
            setup.close()
            barrier = threading.Barrier(2)
            results = []
            results_lock = threading.Lock()
            now = datetime(2026, 12, 1, 20, 0, tzinfo=UTC)

            def attempt(agent_id, lease_id):
                coordinator = MODULE.TaskCoordinator(path)
                barrier.wait()
                try:
                    result = coordinator.claim(
                        243,
                        agent_id,
                        lease_id,
                        30,
                        now=now,
                    )
                except MODULE.ClaimConflict as error:
                    result = error
                finally:
                    coordinator.close()
                with results_lock:
                    results.append(result)

            threads = [
                threading.Thread(target=attempt, args=("agent-a", "lease-a")),
                threading.Thread(target=attempt, args=("agent-b", "lease-b")),
            ]
            for thread in threads:
                thread.start()
            for thread in threads:
                thread.join()

            self.assertEqual(sum(isinstance(result, MODULE.ClaimConflict) for result in results), 1)
            self.assertEqual(sum(isinstance(result, MODULE.Claim) for result in results), 1)

    def test_duplicate_events_are_idempotent(self):
        with tempfile.TemporaryDirectory() as directory:
            coordinator = MODULE.TaskCoordinator(Path(directory) / "coordination.sqlite")
            payload = {"type": "ci.completed", "head": "f3be058"}
            self.assertTrue(coordinator.record_event("event-1", payload, 243))
            self.assertFalse(coordinator.record_event("event-1", payload, 243))
            reordered = {"head": "f3be058", "type": "ci.completed"}
            self.assertFalse(coordinator.record_event("event-1", reordered, 243))
            coordinator.close()

    def test_reused_event_id_with_a_different_payload_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "coordination.sqlite"
            coordinator = MODULE.TaskCoordinator(path)
            original = {"type": "ci.completed", "head": "f3be058"}
            self.assertTrue(coordinator.record_event("event-1", original, 243))

            with self.assertRaises(MODULE.EventConflict) as caught:
                coordinator.record_event(
                    "event-1",
                    {"type": "ci.completed", "head": "9a4093c"},
                    243,
                )
            self.assertEqual(caught.exception.status_code, 409)
            self.assertEqual(
                str(caught.exception),
                "event id is already recorded with a different payload",
            )
            with self.assertRaises(MODULE.EventConflict):
                coordinator.record_event("event-1", original, 242)
            self.assertFalse(coordinator.record_event("event-1", original, 243))
            coordinator.close()

            connection = sqlite3.connect(path)
            rows = connection.execute(
                "SELECT issue_number, payload FROM development_events WHERE event_id = ?",
                ("event-1",),
            ).fetchall()
            connection.close()
            self.assertEqual(rows, [(243, '{"head": "f3be058", "type": "ci.completed"}')])

    def test_competing_event_payloads_leave_a_single_unchanged_record(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "coordination.sqlite"
            setup = MODULE.TaskCoordinator(path)
            setup.close()
            barrier = threading.Barrier(2)
            outcomes = []
            outcomes_lock = threading.Lock()

            def attempt(head):
                coordinator = MODULE.TaskCoordinator(path)
                barrier.wait()
                try:
                    outcome = coordinator.record_event(
                        "event-race",
                        {"type": "ci.completed", "head": head},
                        243,
                    )
                except MODULE.EventConflict as error:
                    outcome = error
                finally:
                    coordinator.close()
                with outcomes_lock:
                    outcomes.append(outcome)

            threads = [
                threading.Thread(target=attempt, args=("aaaaaaa",)),
                threading.Thread(target=attempt, args=("bbbbbbb",)),
            ]
            for thread in threads:
                thread.start()
            for thread in threads:
                thread.join()

            self.assertEqual(sum(outcome is True for outcome in outcomes), 1)
            self.assertEqual(
                sum(isinstance(outcome, MODULE.EventConflict) for outcome in outcomes),
                1,
            )
            connection = sqlite3.connect(path)
            count = connection.execute(
                "SELECT COUNT(*) FROM development_events WHERE event_id = ?",
                ("event-race",),
            ).fetchone()[0]
            connection.close()
            self.assertEqual(count, 1)

    def test_failures_omit_lease_identifiers_and_fencing_material(self):
        lease = "f" * 43
        other_lease = "a" * 43
        recovery_lease = "b" * 43
        fences = []
        for token in (lease, other_lease, recovery_lease):
            fences.append(token)
            fences.append(hashlib.sha256(token.encode("utf-8")).hexdigest())
        now = datetime(2026, 12, 1, 20, 0, tzinfo=UTC)
        expired_at = datetime(2026, 12, 1, 20, 0, 30, tzinfo=UTC)
        with tempfile.TemporaryDirectory() as directory:
            coordinator = MODULE.TaskCoordinator(Path(directory) / "coordination.sqlite")
            coordinator.claim(243, "agent-a", lease, 30, now=now)

            failures = [
                lambda: coordinator.claim(243, "agent-b", other_lease, 30, now=now),
                lambda: coordinator.heartbeat(243, other_lease, 30, now=now),
                lambda: coordinator.release(243, other_lease, now=now),
                lambda: coordinator.heartbeat(243, lease, 0, now=now),
                lambda: coordinator.heartbeat(243, lease, 30, now=expired_at),
                lambda: coordinator.release(243, lease, "completed", now=expired_at),
                lambda: coordinator.claim(244, "agent-b", lease, 30, now=expired_at),
            ]
            coordinator.claim(242, "agent-a", other_lease, 30, now=now)
            coordinator.release(242, other_lease, "blocked", now=now)
            coordinator.reopen_blocked(
                242,
                "agent-b",
                recovery_lease,
                30,
                "recovery-1",
                "issue-comment-9",
                now=now,
            )

            def conflicting_event():
                coordinator.record_event(
                    "event-secret",
                    {"type": "ci.completed", "note": lease},
                    243,
                )
                coordinator.record_event(
                    "event-secret",
                    {"type": "ci.completed", "note": other_lease},
                    243,
                )

            failures.extend(
                [
                    lambda: coordinator.reopen_blocked(
                        242,
                        "agent-c",
                        other_lease,
                        30,
                        "recovery-1",
                        "issue-comment-9",
                        now=now,
                    ),
                    conflicting_event,
                ]
            )
            for failure in failures:
                self._assert_failure_omits_fencing_material(failure, fences)

            source = MODULE_PATH.read_text(encoding="utf-8")
            for line_number, line in enumerate(source.splitlines(), start=1):
                stripped = line.strip()
                publishes = (
                    stripped.startswith("raise ")
                    or "logging." in stripped
                    or "logger." in stripped
                    or stripped.startswith("print(")
                    or "stderr" in stripped
                    or "stdout" in stripped
                )
                if not publishes:
                    continue
                interpolated = any(
                    marker in stripped for marker in ("f\"", "f'", ".format(", "%", "+")
                )
                if interpolated and any(
                    name in stripped for name in ("lease_id", "lease_hash", "fence")
                ):
                    self.fail(f"line {line_number} publishes fencing material")
            coordinator.close()

    def _assert_failure_omits_fencing_material(self, func, secrets):
        log_stream = io.StringIO()
        handler = logging.StreamHandler(log_stream)
        handler.setLevel(logging.DEBUG)
        logger = logging.getLogger()
        previous_level = logger.level
        logger.setLevel(logging.DEBUG)
        logger.addHandler(handler)
        stdout = io.StringIO()
        stderr = io.StringIO()
        try:
            with contextlib.redirect_stdout(stdout), contextlib.redirect_stderr(stderr):
                with self.assertRaises(Exception) as caught:
                    func()
        finally:
            logger.removeHandler(handler)
            logger.setLevel(previous_level)
        rendered = "\n".join(
            [
                str(caught.exception),
                repr(caught.exception),
                stdout.getvalue(),
                stderr.getvalue(),
                log_stream.getvalue(),
            ]
        )
        current = caught.exception
        seen = set()
        while current is not None and id(current) not in seen:
            seen.add(id(current))
            rendered += "\n" + " ".join(str(arg) for arg in current.args)
            current = current.__cause__ or current.__context__
        for secret in secrets:
            self.assertNotIn(secret, rendered)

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

    def test_existing_claim_tokens_are_backfilled_on_upgrade(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "coordination.sqlite"
            connection = sqlite3.connect(path)
            connection.executescript(
                """
                CREATE TABLE task_claims (
                    issue_number INTEGER PRIMARY KEY,
                    agent_id TEXT NOT NULL,
                    lease_id TEXT NOT NULL UNIQUE,
                    lease_expires_at TEXT NOT NULL,
                    state TEXT NOT NULL
                );
                CREATE TABLE development_events (
                    event_id TEXT PRIMARY KEY,
                    issue_number INTEGER,
                    payload TEXT NOT NULL,
                    recorded_at TEXT NOT NULL
                );
                """
            )
            connection.execute(
                """
                INSERT INTO task_claims
                    (issue_number, agent_id, lease_id, lease_expires_at, state)
                VALUES (243, 'agent-a', 'historical-lease', ?, 'released')
                """,
                ("2026-12-01T20:00:30+00:00",),
            )
            connection.commit()
            connection.close()

            coordinator = MODULE.TaskCoordinator(path)
            with self.assertRaises(MODULE.InvalidClaim):
                coordinator.claim(
                    244,
                    "agent-b",
                    "historical-lease",
                    30,
                    now=datetime(2026, 12, 1, 20, 1, tzinfo=UTC),
                )
            coordinator.close()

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
            self.assertEqual(
                tables,
                {"task_claims", "lease_tokens", "development_events", "task_recoveries"},
            )


if __name__ == "__main__":
    unittest.main()
