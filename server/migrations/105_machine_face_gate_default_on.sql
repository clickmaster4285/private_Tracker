-- 105_machine_face_gate_default_on.sql
-- Face Gate is ON by default (it was off since 094). Every PC that registers from now on —
-- a new install, or a PC registering again after "Forget PC" — opens straight to the camera
-- screen at Windows sign-in. The admin can still turn it off per PC (PC detail page).
--
-- Only the default changes: PCs already in the table keep the value an admin chose
-- (Register's ON CONFLICT never touches face_gate, so re-registering keeps it too).
ALTER TABLE machines ALTER COLUMN face_gate SET DEFAULT TRUE;
