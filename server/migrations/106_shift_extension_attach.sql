-- 106: extra time belongs to a shift (2026-12-05).
-- A grant ("give extra time") is attached at grant time to the shift the employee is in now (or
-- just finished): after_shift_id gets the "after the end" minutes, before_shift_id the "before the
-- start" minutes. Grants ADD UP per shift (+10 then +10 = +20). NULL = older grant / no shift that
-- day → the PC applies it to the day's last (after) / first (before) active shift.
ALTER TABLE shift_extensions ADD COLUMN IF NOT EXISTS before_shift_id INTEGER REFERENCES shifts(id) ON DELETE SET NULL;
ALTER TABLE shift_extensions ADD COLUMN IF NOT EXISTS after_shift_id  INTEGER REFERENCES shifts(id) ON DELETE SET NULL;
