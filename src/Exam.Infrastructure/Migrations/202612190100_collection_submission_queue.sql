-- Final submissions in the same exam share one pending check. A shared row
-- lock lets them commit together while excluding the worker's FOR UPDATE
-- and the manual evaluator's upsert until those submissions are visible.
CREATE OR REPLACE FUNCTION exam.queue_collection_submission() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    LOOP
        -- Keep the original queue position when a check is already pending.
        PERFORM 1 FROM exam.collection_pending_checks
         WHERE exam_id = NEW.exam_id FOR SHARE;
        EXIT WHEN FOUND;

        INSERT INTO exam.collection_pending_checks (exam_id) VALUES (NEW.exam_id)
            ON CONFLICT (exam_id) DO NOTHING;
        EXIT WHEN FOUND;
        -- Another writer inserted it. Lock that row on a fresh snapshot or
        -- enqueue again if a worker consumed it before we acquired the lock.
    END LOOP;
    RETURN NULL;
END;
$$;
