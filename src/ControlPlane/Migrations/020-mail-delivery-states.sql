-- Redacted metadata, NOT a durable mail outbox. Pending sends must never be automatically replayed.
create table if not exists hic_mail_delivery_states (
    delivery_key_hash varchar(64) primary key check (delivery_key_hash ~ '^[0-9A-F]{64}$'),
    fingerprint_hash varchar(64) not null check (fingerprint_hash ~ '^[0-9A-F]{64}$'),
    correlation_id uuid not null check (correlation_id <> '00000000-0000-0000-0000-000000000000'),
    recipient_user_id uuid not null references user_identities(id),
    template_key text not null check (template_key in ('hic.password-reset', 'hic.password-changed', 'hic.verified-welcome')),
    version integer not null check (version = 1),
    status integer not null check (status in (0, 1, 2)),
    attempts integer not null check (attempts between 1 and 3),
    created_at_utc timestamptz not null,
    updated_at_utc timestamptz not null
);
create index if not exists ix_hic_mail_delivery_states_owner
    on hic_mail_delivery_states(recipient_user_id, created_at_utc);
