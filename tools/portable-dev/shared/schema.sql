CREATE TABLE coordination_tasks (
    issue_number bigint PRIMARY KEY CHECK (issue_number > 0),
    agent_id text NOT NULL,
    lease_hash text NOT NULL UNIQUE,
    expires_at timestamptz NOT NULL,
    state text NOT NULL CHECK (state IN ('claimed', 'released', 'blocked', 'completed')),
    handover jsonb
);

CREATE TABLE coordination_lease_tokens (
    lease_hash text PRIMARY KEY,
    issue_number bigint NOT NULL,
    agent_id text NOT NULL
);

CREATE TABLE coordination_events (
    event_id text PRIMARY KEY,
    agent_id text NOT NULL,
    request_hash text NOT NULL,
    response jsonb NOT NULL
);

CREATE TABLE coordination_recoveries (
    recovery_id text PRIMARY KEY,
    issue_number bigint NOT NULL CHECK (issue_number > 0),
    agent_id text NOT NULL,
    lease_hash text NOT NULL,
    evidence_reference text NOT NULL,
    recorded_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
