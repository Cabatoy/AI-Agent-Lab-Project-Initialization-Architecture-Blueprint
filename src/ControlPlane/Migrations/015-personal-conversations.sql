-- Versioned product migration applied by the Control Plane migration runner.
-- Requires 010-user-identities.sql.
-- Stores conversation headers only; messages and model context are out of scope.
CREATE TABLE hic_personal_conversations (
  id uuid PRIMARY KEY,
  owner_user_id uuid NOT NULL REFERENCES user_identities(id),
  title text NOT NULL,
  created_at_utc timestamptz NOT NULL
);

CREATE INDEX ix_hic_personal_conversations_owner_created
  ON hic_personal_conversations(owner_user_id, created_at_utc DESC, id);
