-- 120_machine_unique_lan_ip.sql
-- One physical PC → one machines row (by MAC) and one owner per LAN IP.
--
-- DHCP reuse left the same IP on several rows, so admins assigned employees to a
-- stale PC that still showed the live address. Reinstalls also minted a new
-- machine_id (Windows MachineGuid) for the same NIC → duplicate hostname/MAC rows.
--
-- This migration cleans existing data once. Ongoing enforcement lives in
-- Register / Sync (claimLANAddresses + retireSameMAC).

-- 1) Same MAC: keep the newest last_seen_at row; move live assignments onto it; delete older.
DO $$
DECLARE
    r RECORD;
    keeper UUID;
    loser UUID;
BEGIN
    FOR r IN
        SELECT lower(replace(replace(mac_address, '-', ':'), '.', ':')) AS mac
        FROM machines
        WHERE trim(mac_address) <> ''
        GROUP BY 1
        HAVING count(*) > 1
    LOOP
        SELECT id INTO keeper
        FROM machines
        WHERE lower(replace(replace(mac_address, '-', ':'), '.', ':')) = r.mac
        ORDER BY last_seen_at DESC NULLS LAST, registered_at DESC
        LIMIT 1;

        FOR loser IN
            SELECT id FROM machines
            WHERE lower(replace(replace(mac_address, '-', ':'), '.', ':')) = r.mac
              AND id <> keeper
        LOOP
            -- Move live assignments the keeper does not already hold.
            UPDATE machine_assignments a
            SET machine_uuid = keeper, updated_at = NOW()
            WHERE a.machine_uuid = loser
              AND a.status <> 'removed'
              AND NOT EXISTS (
                  SELECT 1 FROM machine_assignments b
                  WHERE b.machine_uuid = keeper
                    AND b.employee_id = a.employee_id
                    AND b.status <> 'removed'
              );

            DELETE FROM machines WHERE id = loser;
        END LOOP;
    END LOOP;
END $$;

-- 2) Exclusive LAN IP: each address stays only on the newest last_seen owner.
DO $$
DECLARE
    ip TEXT;
    keeper UUID;
BEGIN
    FOR ip IN
        SELECT trim(x)
        FROM machines m,
             LATERAL unnest(string_to_array(m.ip_addresses, ',')) AS x
        WHERE trim(x) <> ''
          AND trim(x) ~ '^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$'
          AND trim(x) NOT LIKE '127.%'
        GROUP BY trim(x)
        HAVING count(DISTINCT m.id) > 1
    LOOP
        SELECT m.id INTO keeper
        FROM machines m,
             LATERAL unnest(string_to_array(m.ip_addresses, ',')) AS x
        WHERE trim(x) = ip
        ORDER BY m.last_seen_at DESC NULLS LAST, m.registered_at DESC
        LIMIT 1;

        UPDATE machines m
        SET ip_addresses = COALESCE((
                SELECT string_agg(trim(y), ',' ORDER BY ord)
                FROM unnest(string_to_array(m.ip_addresses, ',')) WITH ORDINALITY AS t(y, ord)
                WHERE trim(y) <> '' AND trim(y) <> ip
            ), '')
        WHERE m.id <> keeper
          AND EXISTS (
              SELECT 1 FROM unnest(string_to_array(m.ip_addresses, ',')) AS z
              WHERE trim(z) = ip
          );
    END LOOP;
END $$;
