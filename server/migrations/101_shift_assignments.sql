-- 101: more than one shift per employee + shift replacement (2026-12-04).
-- The employee's main shift stays employees.shift_id. Each row here is an EXTRA shift for one
-- employee on one PC, from start_date to end_date (NULL = ongoing), on the shift's own working
-- days. replaces_employee_id is set when the employee covers another employee's shift: that
-- employee is then off that shift on those dates (attendance shows "replaced by …").
-- Rules (checked by the API): the employee must be assigned to the PC; a replaced employee must
-- be assigned to the same PC and hold that shift; one employee's shifts never overlap in time;
-- the same shift is never held by two employees on the same PC on the same date.
CREATE TABLE IF NOT EXISTS employee_shift_assignments (
    id                   UUID        PRIMARY KEY DEFAULT gen_random_uuid(),
    employee_id          VARCHAR(20) NOT NULL REFERENCES employees(employee_id) ON DELETE CASCADE,
    shift_id             INTEGER     NOT NULL REFERENCES shifts(id) ON DELETE RESTRICT,
    machine_uuid         UUID        NOT NULL REFERENCES machines(id) ON DELETE CASCADE,
    start_date           DATE        NOT NULL,
    end_date             DATE,
    replaces_employee_id VARCHAR(20) REFERENCES employees(employee_id) ON DELETE SET NULL,
    reason               TEXT        NOT NULL DEFAULT '',
    created_by           TEXT        NOT NULL DEFAULT '',
    created_at           TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    deleted_at           TIMESTAMPTZ,
    CONSTRAINT esa_dates_chk   CHECK (end_date IS NULL OR end_date >= start_date),
    CONSTRAINT esa_replace_chk CHECK (replaces_employee_id IS NULL OR replaces_employee_id <> employee_id)
);

CREATE INDEX IF NOT EXISTS idx_esa_employee  ON employee_shift_assignments (employee_id)          WHERE deleted_at IS NULL;
CREATE INDEX IF NOT EXISTS idx_esa_replaces  ON employee_shift_assignments (replaces_employee_id) WHERE deleted_at IS NULL AND replaces_employee_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS idx_esa_machine   ON employee_shift_assignments (machine_uuid, shift_id) WHERE deleted_at IS NULL;
