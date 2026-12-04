-- 100: live alert feed for the web ("every unwanted moment" → pop-up, bell, flashing page).
-- Every new row in dlp_alerts — whatever code path inserted it (PC security alerts, DLP sync,
-- ScreenGuard copies) — wakes the API through LISTEN/NOTIFY; the API pushes it to open web pages.
CREATE OR REPLACE FUNCTION notify_dlp_alert_inserted() RETURNS trigger AS $$
BEGIN
    PERFORM pg_notify('dlp_alert_inserted', NEW.id::text);
    RETURN NULL;
END;
$$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS trg_dlp_alerts_notify ON dlp_alerts;
CREATE TRIGGER trg_dlp_alerts_notify AFTER INSERT ON dlp_alerts
    FOR EACH ROW EXECUTE FUNCTION notify_dlp_alert_inserted();

-- Bell: alerts newer than this are "unread" for that admin.
ALTER TABLE users ADD COLUMN IF NOT EXISTS alerts_seen_at TIMESTAMPTZ NOT NULL DEFAULT now();
CREATE INDEX IF NOT EXISTS idx_dlp_alerts_created ON dlp_alerts (created_at DESC);
