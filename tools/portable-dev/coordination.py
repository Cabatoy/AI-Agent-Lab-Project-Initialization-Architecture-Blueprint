from __future__ import annotations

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
    """Raised when a heartbeat or release does not match the active claim."""


class TaskCoordinator:
    """Small SQLite-backed reference store for exclusive task claims.

    SQLite is used only to demonstrate restart-safe coordination without adding
    a service dependency. Production deployment still requires an approved
    shared store and concurrency review.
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
            CREATE TABLE IF NOT EXISTS development_events (
                event_id TEXT PRIMARY KEY,
                issue_number INTEGER,
                payload TEXT NOT NULL,
                recorded_at TEXT NOT NULL
            );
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

        observed_at = (now or datetime.now(UTC)).astimezone(UTC)
        expires_at = observed_at + timedelta(seconds=lease_seconds)
        self._connection.execute("BEGIN IMMEDIATE")
        try:
            row = self._connection.execute(
                "SELECT * FROM task_claims WHERE issue_number = ?",
                (issue_number,),
            ).fetchone()
            if row is not None:
                active = row["state"] == "claimed" and _parse_timestamp(row["lease_expires_at"]) > observed_at
                if active and row["lease_id"] != lease_id:
                    raise ClaimConflict(f"issue {issue_number} is claimed by {row['agent_id']}")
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
        observed_at = (now or datetime.now(UTC)).astimezone(UTC)
        row = self._connection.execute(
            "SELECT * FROM task_claims WHERE issue_number = ? AND lease_id = ?",
            (issue_number, lease_id),
        ).fetchone()
        if row is None or row["state"] != "claimed" or _parse_timestamp(row["lease_expires_at"]) <= observed_at:
            raise InvalidClaim(f"lease {lease_id} is not active")
        expires_at = observed_at + timedelta(seconds=lease_seconds)
        self._connection.execute(
            "UPDATE task_claims SET lease_expires_at = ? WHERE issue_number = ? AND lease_id = ?",
            (_timestamp(expires_at), issue_number, lease_id),
        )
        return Claim(issue_number, row["agent_id"], lease_id, expires_at)

    def release(self, issue_number: int, lease_id: str, state: str = "released") -> None:
        if state not in {"released", "completed", "blocked"}:
            raise ValueError("invalid terminal claim state")
        updated = self._connection.execute(
            """
            UPDATE task_claims
            SET state = ?
            WHERE issue_number = ? AND lease_id = ? AND state = 'claimed'
            """,
            (state, issue_number, lease_id),
        ).rowcount
        if updated != 1:
            raise InvalidClaim(f"lease {lease_id} is not active")

    def record_event(self, event_id: str, payload: dict, issue_number: Optional[int] = None) -> bool:
        if not event_id:
            raise ValueError("event_id is required")
        inserted = self._connection.execute(
            """
            INSERT OR IGNORE INTO development_events
                (event_id, issue_number, payload, recorded_at)
            VALUES (?, ?, ?, ?)
            """,
            (event_id, issue_number, json.dumps(payload, sort_keys=True), _timestamp(datetime.now(UTC))),
        ).rowcount
        return inserted == 1
