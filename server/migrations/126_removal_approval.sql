-- 126: Two-person approval for Remote Tracker Removal.
--
-- Removing the tracker from a PC now needs two different administrators: one requests it, a
-- second approves. Only on approval is the uninstall command queued to the PC. This stops a
-- single administrator from stripping protection off any seat on their own.

CREATE TABLE IF NOT EXISTS machine_removal_requests (
    id                UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    machine_uuid      UUID NOT NULL REFERENCES machines(id) ON DELETE CASCADE,
    requested_by      TEXT NOT NULL,
    requested_by_name TEXT NOT NULL DEFAULT '',
    reason            TEXT NOT NULL DEFAULT '',
    status            TEXT NOT NULL DEFAULT 'pending'
                        CHECK (status IN ('pending', 'approved', 'rejected', 'cancelled')),
    decided_by        TEXT NOT NULL DEFAULT '',
    decided_by_name   TEXT NOT NULL DEFAULT '',
    decided_at        TIMESTAMPTZ NULL,
    created_at        TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

-- At most one open request per PC.
CREATE UNIQUE INDEX IF NOT EXISTS idx_removal_req_live
    ON machine_removal_requests (machine_uuid) WHERE status = 'pending';
CREATE INDEX IF NOT EXISTS idx_removal_req_status
    ON machine_removal_requests (status, created_at DESC);
