-- Versioned product migration applied by the Control Plane migration runner.
-- Requires 010-user-identities.sql.
-- Legacy preview tasks remain separate and are not assigned to any account.
CREATE TABLE hic_personal_tasks (
  id uuid PRIMARY KEY,
  owner_user_id uuid NOT NULL REFERENCES user_identities(id),
  title text NOT NULL,
  description text NOT NULL,
  created_at_utc timestamptz NOT NULL
);

CREATE INDEX ix_hic_personal_tasks_owner_created
  ON hic_personal_tasks(owner_user_id, created_at_utc DESC, id);
