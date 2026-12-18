-- 已读只影响管理员自己的侧栏提醒，不修改账号的审批状态和登录权限。
CREATE TABLE IF NOT EXISTS exam.operator_approval_reads
(
    administrator_key text NOT NULL REFERENCES exam.operator_accounts (username_key) ON DELETE CASCADE,
    applicant_key text NOT NULL REFERENCES exam.operator_accounts (username_key) ON DELETE CASCADE,
    PRIMARY KEY (administrator_key, applicant_key)
);
