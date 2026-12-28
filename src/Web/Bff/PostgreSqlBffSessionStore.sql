-- PostgreSQL BFF atomic session store, explicit deployment migration.
-- Apply to ConnectionStrings:BffSessions before enabling BFF.
-- Idempotent for a clean schema, not a drift repair tool.
CREATE TABLE IF NOT EXISTS public.foundation_bff_sessions (
    session_key varchar(80) COLLATE "C" NOT NULL
        CONSTRAINT pk_foundation_bff_sessions PRIMARY KEY,
    subject_id uuid NULL,
    ticket_ciphertext bytea NULL,
    created_utc timestamptz NOT NULL,
    expires_utc timestamptz NOT NULL,
    absolute_expires_utc timestamptz NOT NULL,
    revoked_utc timestamptz NULL,
    revision bigint NOT NULL DEFAULT 1,
    CONSTRAINT ck_foundation_bff_expiry CHECK (
        expires_utc <= absolute_expires_utc
        AND absolute_expires_utc <= created_utc + interval '24 hours'),
    CONSTRAINT ck_foundation_bff_revocation CHECK (
        (revoked_utc IS NULL AND ticket_ciphertext IS NOT NULL)
        OR (revoked_utc IS NOT NULL AND ticket_ciphertext IS NULL)),
    CONSTRAINT ck_foundation_bff_subject CHECK (
        revoked_utc IS NOT NULL OR subject_id IS NOT NULL)
);
CREATE INDEX IF NOT EXISTS ix_foundation_bff_cleanup
    ON public.foundation_bff_sessions(absolute_expires_utc, revoked_utc);
CREATE INDEX IF NOT EXISTS ix_foundation_bff_subject_active
    ON public.foundation_bff_sessions(subject_id, revoked_utc);
