CREATE TABLE IF NOT EXISTS exam.operator_access_revision (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    revision bigint NOT NULL DEFAULT 0
);
INSERT INTO exam.operator_access_revision (singleton) VALUES (true) ON CONFLICT DO NOTHING;
