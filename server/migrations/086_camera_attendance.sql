-- Camera attendance: the separate camera_worker (GPU) reads every CCTV camera over RTSP,
-- recognises enrolled employee faces (buffalo_l, same templates as Enroll Face) and reports
-- each detection here. work_date is the employee's shift work date at detected_at (night
-- shifts belong to the date the shift started). A detection inside the current shift window
-- opens the employee's PC internet (DLP camera gate).
CREATE TABLE IF NOT EXISTS camera_attendance_events (
    id                UUID PRIMARY KEY,
    employee_id       VARCHAR(20)  NOT NULL REFERENCES employees(employee_id) ON DELETE CASCADE,
    camera_id         BIGINT       REFERENCES cctv_cameras(id) ON DELETE SET NULL,
    camera_name       TEXT         NOT NULL DEFAULT '',
    site_name         TEXT         NOT NULL DEFAULT '',
    detected_at       TIMESTAMPTZ  NOT NULL,
    work_date         DATE         NOT NULL,
    score             DOUBLE PRECISION NOT NULL DEFAULT 0,
    face_px           INT          NOT NULL DEFAULT 0,
    snapshot_rel_path TEXT         NOT NULL DEFAULT '',
    snapshot_bytes    INT          NOT NULL DEFAULT 0,
    created_at        TIMESTAMPTZ  NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS idx_camera_attendance_emp_time
    ON camera_attendance_events (employee_id, detected_at DESC);
CREATE INDEX IF NOT EXISTS idx_camera_attendance_date_emp
    ON camera_attendance_events (work_date, employee_id, detected_at);
CREATE INDEX IF NOT EXISTS idx_camera_attendance_time
    ON camera_attendance_events (detected_at DESC);
