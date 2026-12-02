-- Versioned product migration applied by the Control Plane migration runner.
-- Requires 010-user-identities.sql.
-- Stores only per-account daily counts; provider credentials are never stored.
CREATE TABLE hic_operator_key_daily_usage (
  owner_user_id uuid NOT NULL REFERENCES user_identities(id),
  usage_date_utc date NOT NULL,
  job_count integer NOT NULL CHECK (job_count > 0),
  PRIMARY KEY (owner_user_id, usage_date_utc)
);
