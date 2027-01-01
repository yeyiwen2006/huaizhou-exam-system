-- Public keys only. Existing sessions and final answers are unchanged.
CREATE TABLE IF NOT EXISTS exam.emergency_answer_keys
(
    participation_id text NOT NULL,
    entry_version bigint NOT NULL,
    authorization_version bigint NOT NULL,
    device_id text NOT NULL,
    public_key bytea NOT NULL,
    PRIMARY KEY (participation_id, entry_version, authorization_version, device_id)
);
