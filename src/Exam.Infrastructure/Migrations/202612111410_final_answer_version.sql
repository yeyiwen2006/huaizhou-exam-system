-- 历史答卷没有终交版本，保留 NULL。新版答卷在首次收卷事务中写入本机冻结版本。
ALTER TABLE exam.final_submissions
    ADD COLUMN answer_version bigint NULL CHECK (answer_version > 0);
