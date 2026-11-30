-- Manual, opt-in migration. Requires 015-personal-conversations.sql.
CREATE TABLE hic_personal_conversation_messages (
  id uuid PRIMARY KEY,
  conversation_id uuid NOT NULL REFERENCES hic_personal_conversations(id),
  text text NOT NULL,
  created_at_utc timestamptz NOT NULL
);

CREATE INDEX ix_hic_personal_conversation_messages_conversation_created
  ON hic_personal_conversation_messages(conversation_id, created_at_utc, id);
