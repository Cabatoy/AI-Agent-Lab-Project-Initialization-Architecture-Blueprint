from __future__ import annotations

import hmac
import json
import sqlite3
from dataclasses import dataclass
from datetime import datetime, timedelta, timezone
from pathlib import Path
from typing import Optional


UTC = timezone.utc


def _timestamp(value: datetime) -> str:
    return value.astimezone(UTC).isoformat()


def _parse_timestamp(value: str) -> datetime:
    return datetime.fromisoformat(value).astimezone(UTC)


@dataclass(frozen=True)
class Claim:
    issue_number: int
    agent_id: str
    lease_id: str
    lease_expires_at: datetime


class ClaimConflict(Exception):
    """Raised when an unexpired claim belongs to another agent."""


class InvalidClaim(Exception):
    """Raised when a lease token does not own the active task claim."""


class TerminalTask(Exception):
    """Raised when a completed or blocked task is claimed again."""


class EventConflict(Exception):
    """Raised when an event id is reused with a different payload.

    This is the offline equivalent of the shared service's HTTP 409. The
    message deliberately omits the event body, which may contain a lease.
    """

    status_code = 409


class TaskCoordinator:
    """Small SQLite-backed reference store for exclusive task claims.

    SQLite is used only to demonstrate restart-safe coordination without adding
    a service dependency. Production deployment still requires an approved
    shared store and concurrency review. Errors from this reference name the
    failed condition only; they do not include lease identifiers or fencing
    material.
    """

    def __init__(self, path: str | Path):
        self._connection = sqlite3.connect(path, isolation_level=None)
        self._connection.row_factory = sqlite3.Row
        self._connection.execute("PRAGMA foreign_keys = ON")
        self._connection.executescript(
            """
            CREATE TABLE IF NOT EXISTS task_claims (
                issue_number INTEGER PRIMARY KEY,
                agent_id TEXT NOT NULL,
                lease_id TEXT NOT NULL UNIQUE,
                lease_expires_at TEXT NOT NULL,
                state TEXT NOT NULL CHECK (state IN ('claimed', 'released', 'completed', 'blocked'))
            );
            CREATE TABLE IF NOT EXISTS lease_tokens (
                lease_id TEXT PRIMARY KEY,
                issue_number INTEGER NOT NULL,
                agent_id TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS development_events (
                event_id TEXT PRIMARY KEY,
                issue_number INTEGER,
                payload TEXT NOT NULL,
                recorded_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS task_recoveries (
                recovery_id TEXT PRIMARY KEY,
                issue_number INTEGER NOT NULL,
                agent_id TEXT NOT NULL,
                lease_id TEXT NOT NULL,
                evidence_reference TEXT NOT NULL,
                recorded_at TEXT NOT NULL
            );
            INSERT OR IGNORE INTO lease_tokens (lease_id, issue_number, agent_id)
            SELECT lease_id, issue_number, agent_id FROM task_claims;
            """
        )

    def close(self) -> None:
        self._connection.close()

    def claim(
        self,
        issue_number: int,
        agent_id: str,
        lease_id: str,
        lease_seconds: int,
        *,
        now: Optional[datetime] = None,
    ) -> Claim:
        if issue_number < 1 or not agent_id or not lease_id or lease_seconds < 1:
            raise ValueError("issue_number, agent_id, lease_id and lease_seconds are required")

        self._connection.execute("BEGIN IMMEDIATE")
        try:
            observed_at = (now or datetime.now(UTC)).astimezone(UTC)
            expires_at = observed_at + timedelta(seconds=lease_seconds)
            row = self._connection.execute(
                "SELECT * FROM task_claims WHERE issue_number = ?",
                (issue_number,),
            ).fetchone()
            if row is not None:
                if row["state"] in {"completed", "blocked"}:
                    raise TerminalTask(f"issue {issue_number} is {row['state']}")
                active = (
                    row["state"] == "claimed"
                    and _parse_timestamp(row["lease_expires_at"]) > observed_at
                )
                if active:
                    if row["agent_id"] != agent_id or row["lease_id"] != lease_id:
                        raise ClaimConflict(f"issue {issue_number} is claimed by {row['agent_id']}")
                    updated = self._connection.execute(
                        """
                        UPDATE task_claims
                        SET lease_expires_at = ?
                        WHERE issue_number = ? AND agent_id = ? AND lease_id = ?
                          AND state = 'claimed' AND lease_expires_at > ?
                        """,
                        (
                            _timestamp(expires_at),
                            issue_number,
                            agent_id,
                            lease_id,
                            _timestamp(observed_at),
                        ),
                    ).rowcount
                    if updated != 1:
                        raise InvalidClaim("lease is not active")
                    self._connection.execute("COMMIT")
                    return Claim(issue_number, agent_id, lease_id, expires_at)
                if row["lease_id"] == lease_id:
                    raise InvalidClaim("an expired or released lease token cannot be reused")

            token = self._connection.execute(
                "SELECT 1 FROM lease_tokens WHERE lease_id = ?",
                (lease_id,),
            ).fetchone()
            if token is not None:
                raise InvalidClaim("lease tokens cannot be reused")
            self._connection.execute(
                "INSERT INTO lease_tokens (lease_id, issue_number, agent_id) VALUES (?, ?, ?)",
                (lease_id, issue_number, agent_id),
            )
            if row is not None:
                self._connection.execute(
                    """
                    UPDATE task_claims
                    SET agent_id = ?, lease_id = ?, lease_expires_at = ?, state = 'claimed'
                    WHERE issue_number = ?
                    """,
                    (agent_id, lease_id, _timestamp(expires_at), issue_number),
                )
            else:
                self._connection.execute(
                    """
                    INSERT INTO task_claims
                        (issue_number, agent_id, lease_id, lease_expires_at, state)
                    VALUES (?, ?, ?, ?, 'claimed')
                    """,
                    (issue_number, agent_id, lease_id, _timestamp(expires_at)),
                )
            self._connection.execute("COMMIT")
        except Exception:
            if self._connection.in_transaction:
                self._connection.execute("ROLLBACK")
            raise
        return Claim(issue_number, agent_id, lease_id, expires_at)

    def reopen_blocked(
        self,
        issue_number: int,
        agent_id: str,
        lease_id: str,
        lease_seconds: int,
        recovery_id: str,
        evidence_reference: str,
        *,
        now: Optional[datetime] = None,
    ) -> Claim:
        if (
            issue_number < 1
            or not agent_id
            or not lease_id
            or lease_seconds < 1
            or not recovery_id
            or not evidence_reference
        ):
            raise ValueError(
                "issue_number, agent_id, lease_id, positive lease_seconds, "
                "recovery_id and evidence_reference are required"
            )

        self._connection.execute("BEGIN IMMEDIATE")
        try:
            observed_at = (now or datetime.now(UTC)).astimezone(UTC)
            existing_recovery = self._connection.execute(
                "SELECT * FROM task_recoveries WHERE recovery_id = ?",
                (recovery_id,),
            ).fetchone()
            if existing_recovery is not None:
                if (
                    existing_recovery["issue_number"] != issue_number
                    or existing_recovery["agent_id"] != agent_id
                    or existing_recovery["lease_id"] != lease_id
                    or existing_recovery["evidence_reference"] != evidence_reference
                ):
                    raise InvalidClaim("recovery_id is already bound to another recovery")
                row = self._connection.execute(
                    """
                    SELECT lease_expires_at FROM task_claims
                    WHERE issue_number = ? AND agent_id = ? AND lease_id = ?
                      AND state = 'claimed' AND lease_expires_at > ?
                    """,
                    (issue_number, agent_id, lease_id, _timestamp(observed_at)),
                ).fetchone()
                if row is None:
                    raise InvalidClaim("recovery lease is no longer active")
                self._connection.execute("COMMIT")
                return Claim(
                    issue_number,
                    agent_id,
                    lease_id,
                    _parse_timestamp(row["lease_expires_at"]),
                )

            row = self._connection.execute(
                "SELECT state FROM task_claims WHERE issue_number = ?",
                (issue_number,),
            ).fetchone()
            if row is None or row["state"] != "blocked":
                if row is not None and row["state"] == "completed":
                    raise TerminalTask(f"issue {issue_number} is completed")
                raise InvalidClaim(f"issue {issue_number} is not blocked")

            token = self._connection.execute(
                "SELECT 1 FROM lease_tokens WHERE lease_id = ?",
                (lease_id,),
            ).fetchone()
            if token is not None:
                raise InvalidClaim("lease tokens cannot be reused")

            expires_at = observed_at + timedelta(seconds=lease_seconds)
            self._connection.execute(
                """
                INSERT INTO task_recoveries
                    (recovery_id, issue_number, agent_id, lease_id,
                     evidence_reference, recorded_at)
                VALUES (?, ?, ?, ?, ?, ?)
                """,
                (
                    recovery_id,
                    issue_number,
                    agent_id,
                    lease_id,
                    evidence_reference,
                    _timestamp(observed_at),
                ),
            )
            self._connection.execute(
                "INSERT INTO lease_tokens (lease_id, issue_number, agent_id) VALUES (?, ?, ?)",
                (lease_id, issue_number, agent_id),
            )
            updated = self._connection.execute(
                """
                UPDATE task_claims
                SET agent_id = ?, lease_id = ?, lease_expires_at = ?, state = 'claimed'
                WHERE issue_number = ? AND state = 'blocked'
                """,
                (agent_id, lease_id, _timestamp(expires_at), issue_number),
            ).rowcount
            if updated != 1:
                raise InvalidClaim(f"issue {issue_number} is no longer blocked")
            self._connection.execute("COMMIT")
        except Exception:
            if self._connection.in_transaction:
                self._connection.execute("ROLLBACK")
            raise
        return Claim(issue_number, agent_id, lease_id, expires_at)

    def heartbeat(
        self,
        issue_number: int,
        lease_id: str,
        lease_seconds: int,
        *,
        now: Optional[datetime] = None,
    ) -> Claim:
        if issue_number < 1 or not lease_id or lease_seconds < 1:
            raise ValueError("issue_number, lease_id and positive lease_seconds are required")

        self._connection.execute("BEGIN IMMEDIATE")
        try:
            observed_at = (now or datetime.now(UTC)).astimezone(UTC)
            row = self._connection.execute(
                """
                SELECT agent_id FROM task_claims
                WHERE issue_number = ? AND lease_id = ? AND state = 'claimed'
                  AND lease_expires_at > ?
                """,
                (issue_number, lease_id, _timestamp(observed_at)),
            ).fetchone()
            if row is None:
                raise InvalidClaim("lease is not active")
            expires_at = observed_at + timedelta(seconds=lease_seconds)
            updated = self._connection.execute(
                """
                UPDATE task_claims
                SET lease_expires_at = ?
                WHERE issue_number = ? AND agent_id = ? AND lease_id = ?
                  AND state = 'claimed' AND lease_expires_at > ?
                """,
                (
                    _timestamp(expires_at),
                    issue_number,
                    row["agent_id"],
                    lease_id,
                    _timestamp(observed_at),
                ),
            ).rowcount
            if updated != 1:
                raise InvalidClaim("lease is not active")
            self._connection.execute("COMMIT")
        except Exception:
            if self._connection.in_transaction:
                self._connection.execute("ROLLBACK")
            raise
        return Claim(issue_number, row["agent_id"], lease_id, expires_at)

    def release(
        self,
        issue_number: int,
        lease_id: str,
        state: str = "released",
        *,
        now: Optional[datetime] = None,
    ) -> None:
        if state not in {"released", "completed", "blocked"}:
            raise ValueError("invalid terminal claim state")
        self._connection.execute("BEGIN IMMEDIATE")
        try:
            observed_at = (now or datetime.now(UTC)).astimezone(UTC)
            updated = self._connection.execute(
                """
                UPDATE task_claims
                SET state = ?
                WHERE issue_number = ? AND lease_id = ? AND state = 'claimed'
                  AND lease_expires_at > ?
                """,
                (state, issue_number, lease_id, _timestamp(observed_at)),
            ).rowcount
            if updated != 1:
                raise InvalidClaim("lease is not active")
            self._connection.execute("COMMIT")
        except Exception:
            if self._connection.in_transaction:
                self._connection.execute("ROLLBACK")
            raise

    def record_event(self, event_id: str, payload: dict, issue_number: Optional[int] = None) -> bool:
        if not event_id:
            raise ValueError("event_id is required")
        encoded = json.dumps(payload, sort_keys=True)
        self._connection.execute("BEGIN IMMEDIATE")
        try:
            existing = self._connection.execute(
                "SELECT issue_number, payload FROM development_events WHERE event_id = ?",
                (event_id,),
            ).fetchone()
            if existing is not None:
                same_record = (
                    existing["issue_number"] == issue_number
                    and hmac.compare_digest(existing["payload"], encoded)
                )
                if same_record:
                    self._connection.execute("COMMIT")
                    return False
                raise EventConflict("event id is already recorded with a different payload")
            self._connection.execute(
                """
                INSERT INTO development_events
                    (event_id, issue_number, payload, recorded_at)
                VALUES (?, ?, ?, ?)
                """,
                (event_id, issue_number, encoded, _timestamp(datetime.now(UTC))),
            )
            self._connection.execute("COMMIT")
        except Exception:
            if self._connection.in_transaction:
                self._connection.execute("ROLLBACK")
            raise
        return True
