-- Versioned product migration applied by the Control Plane migration runner.
-- Requires 014-personal-tasks.sql. Provider credentials are not stored.
CREATE TABLE hic_personal_task_runs (
  id uuid PRIMARY KEY,
  owner_user_id uuid NOT NULL REFERENCES user_identities(id),
  task_id uuid NOT NULL REFERENCES hic_personal_tasks(id),
  provider_id text NOT NULL,
  status text NOT NULL,
  output_text text NULL,
  error_code text NULL,
  created_at_utc timestamptz NOT NULL,
  completed_at_utc timestamptz NULL,
  CONSTRAINT hic_personal_task_runs_status_chk CHECK (status IN ('Executing', 'Completed', 'Failed')),
  CONSTRAINT hic_personal_task_runs_terminal_chk CHECK (
    (status = 'Executing' AND completed_at_utc IS NULL AND output_text IS NULL AND error_code IS NULL)
    OR (status = 'Completed' AND completed_at_utc IS NOT NULL AND error_code IS NULL)
    OR (status = 'Failed' AND completed_at_utc IS NOT NULL AND output_text IS NULL AND error_code IS NOT NULL)
  )
);

CREATE INDEX ix_hic_personal_task_runs_owner_task
  ON hic_personal_task_runs(owner_user_id, task_id, created_at_utc DESC, id);
