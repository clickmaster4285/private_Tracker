-- 124_machine_place_heartbeat.sql
-- "PC disconnected" alerts: within 60 s, with the reason, grouped, and named by seat.
--   seat / room / floor   — where the PC stands (typed on the web PC page); shown in alerts
--                           instead of a bare computer name.
--   fast_heartbeat        — TRUE once the PC has sent the 15 s heartbeat (tracker 0.0.58+): such
--                           a PC alerts after 60 s of silence, an older one keeps 3 min.
--   goodbye_at / _reason  — the PC's last message before a clean stop
--                           (shutdown | service_stop).
--   disconnect_alert_id   — the open alert (one PC, or one for a whole area) that covers this PC.
ALTER TABLE machines ADD COLUMN IF NOT EXISTS seat  TEXT NOT NULL DEFAULT '';
ALTER TABLE machines ADD COLUMN IF NOT EXISTS room  TEXT NOT NULL DEFAULT '';
ALTER TABLE machines ADD COLUMN IF NOT EXISTS floor TEXT NOT NULL DEFAULT '';
ALTER TABLE machines ADD COLUMN IF NOT EXISTS fast_heartbeat BOOLEAN NOT NULL DEFAULT FALSE;
ALTER TABLE machines ADD COLUMN IF NOT EXISTS goodbye_at TIMESTAMPTZ NULL;
ALTER TABLE machines ADD COLUMN IF NOT EXISTS goodbye_reason TEXT NOT NULL DEFAULT '';
ALTER TABLE machines ADD COLUMN IF NOT EXISTS disconnect_alert_id UUID NULL;

-- A PC that already has an open alert from the old sweep is covered by it.
UPDATE machines m SET disconnect_alert_id = d.id
FROM dlp_alerts d
WHERE d.machine_id = m.machine_id AND d.type = 'machine_disconnected' AND d.status = 'open'
  AND m.disconnect_alert_id IS NULL AND m.machine_id <> '';
