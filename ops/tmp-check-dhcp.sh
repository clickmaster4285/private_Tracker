#!/bin/bash
cd /var/www/AlphaMonitoring/server || exit 1
export PGPASSWORD=$(grep -m1 '^DB_PASSWORD=' .env | cut -d= -f2- | tr -d '"' | tr -d "'")
echo "=== DISK ==="
df -h / | tail -1
echo
echo "=== IMAGE SIZE ==="
ls -lh media/pxe/tftp/Boot/boot.wim media/pxe/windows/sources/install.wim 2>/dev/null
echo
echo "=== DHCP POOL ==="
echo "configured: 192.168.50.150-192.168.50.180 (31 addresses)"
LEASEF=
for f in /var/lib/misc/dnsmasq.leases /var/lib/dnsmasq/dnsmasq.leases /var/lib/misc/dnsmasq.leases; do
  [ -f "$f" ] && LEASEF=$f && break
done
if [ -n "$LEASEF" ]; then
  echo "lease file: $LEASEF"
  echo "lease count: $(wc -l < "$LEASEF")"
  echo "--- leases ---"
  cat "$LEASEF"
else
  echo "no lease file found"
  find /var/lib -name '*dnsmasq*lease*' 2>/dev/null
fi
echo
echo "=== recent no address available ==="
journalctl --since "30 min ago" 2>/dev/null | grep -c "no address available" || true
echo
echo "=== PC STATUS COUNTS ==="
psql -h 127.0.0.1 -U alpha_monitoring -d alpha_ai_tracker -c "SELECT status, count(*) FROM os_deploy_pcs GROUP BY 1 ORDER BY 1;"
echo
echo "=== LATEST 12 PCS ==="
psql -h 127.0.0.1 -U alpha_monitoring -d alpha_ai_tracker -c "SELECT mac, computer_name, status, stage, last_seen_at FROM os_deploy_pcs ORDER BY last_seen_at DESC NULLS LAST LIMIT 12;"
