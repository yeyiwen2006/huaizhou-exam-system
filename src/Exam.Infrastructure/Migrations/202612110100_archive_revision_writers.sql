-- A live PostgreSQL backend owns its PID exclusively. Different transactions can
-- therefore advance the same exam's revision without locking another writer's row.
-- Keep the original non-negative buckets in the sum, including tokens issued before
-- this upgrade. PID reuse is safe after the earlier backend has closed.
ALTER TABLE exam.exam_archive_revisions ALTER COLUMN bucket TYPE integer;

CREATE OR REPLACE FUNCTION exam.advance_exam_archive_revision() RETURNS trigger
LANGUAGE plpgsql AS $$
DECLARE
    ids text[];
    receipt jsonb;
BEGIN
    CASE TG_ARGV[0]
        WHEN 'exam' THEN ids := ARRAY[OLD.exam_id, NEW.exam_id];
        WHEN 'sessions' THEN ids := OLD.exam_ids || NEW.exam_ids;
        WHEN 'participation' THEN
            SELECT array_agg(exam_id) INTO ids FROM exam.participations
            WHERE participation_id = ANY(ARRAY[OLD.participation_id, NEW.participation_id]);
        WHEN 'submission' THEN
            SELECT array_agg(exam_id) INTO ids FROM exam.final_submissions
            WHERE submission_id = ANY(ARRAY[OLD.submission_id, NEW.submission_id]);
        WHEN 'command' THEN
            SELECT array_agg(exam_id) INTO ids FROM exam.command_events WHERE event_id = ANY(ARRAY[OLD.event_id, NEW.event_id]);
        WHEN 'roster' THEN
            SELECT array_agg(substr(scope, length('roster:') + 1)) INTO ids FROM unnest(ARRAY[OLD.scope, NEW.scope]) s(scope)
            WHERE starts_with(scope, 'roster:');
        WHEN 'receipt' THEN
            -- Match the same exam and participation identity fields as the portable archive.
            receipt := jsonb_build_array(OLD.response_json, NEW.response_json);
            SELECT array_agg(id) INTO ids FROM (
                SELECT jsonb_array_elements_text(jsonb_path_query_array(receipt, '$.**.examId') ||
                                                 jsonb_path_query_array(receipt, '$.**.ExamId')) AS id
                UNION
                SELECT p.exam_id FROM exam.participations p WHERE p.participation_id IN (
                    SELECT jsonb_array_elements_text(jsonb_path_query_array(receipt, '$.**.participationId') ||
                                                     jsonb_path_query_array(receipt, '$.**.ParticipationId')))
            ) touched;
    END CASE;
    INSERT INTO exam.exam_archive_revisions AS r (exam_id, bucket, revision, last_writer)
    SELECT DISTINCT id, -pg_backend_pid(), 1, pg_current_xact_id()
    FROM unnest(ids) AS u(id) WHERE id IS NOT NULL ORDER BY id
    ON CONFLICT (exam_id, bucket) DO UPDATE
    SET revision = r.revision + 1, last_writer = EXCLUDED.last_writer
    WHERE r.last_writer <> EXCLUDED.last_writer;
    RETURN NULL;
END;
$$;
