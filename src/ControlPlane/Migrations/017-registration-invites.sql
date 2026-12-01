-- Manual, opt-in migration for invite-based registration.
CREATE TABLE hic_registration_invites (
  verifier bytea PRIMARY KEY CHECK (octet_length(verifier) = 32),
  normalized_email text NOT NULL,
  expires_at_utc timestamptz NOT NULL,
  redeemed_at_utc timestamptz
);
