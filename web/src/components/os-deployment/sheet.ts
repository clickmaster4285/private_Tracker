// Excel / CSV reading for the OS Deployment pages (PC list import, product key upload).
import * as XLSX from 'xlsx';

export const MAC_RE = /^[0-9A-Fa-f]{2}([-:.]?[0-9A-Fa-f]{2}){5}$/;
export const IP_RE = /^(\d{1,3}\.){3}\d{1,3}$/;
export const KEY_RE = /^[A-Za-z0-9]{5}(-[A-Za-z0-9]{5}){4}$/;

/** All rows of the first sheet as text cells (Excel, ODS or CSV). */
export async function readSheetRows(f: File): Promise<string[][]> {
  const wb = XLSX.read(await f.arrayBuffer(), { type: 'array' });
  const ws = wb.Sheets[wb.SheetNames[0]];
  const rows = XLSX.utils.sheet_to_json<unknown[]>(ws, { header: 1, defval: '', raw: false });
  return rows.map((r) => r.map((c) => String(c ?? '').trim()));
}

export function sheetText(rows: string[][]) {
  return rows.map((r) => r.join('\t')).join('\n');
}

export type PlanRow = { mac: string; hostname: string; staticIp: string; productKey: string };

/**
 * Turns sheet rows into PCs. Columns are found by their heading (MAC / Computer name / Static IP /
 * Product key, in any order and wording); without headings each cell is recognised by its shape.
 */
export function rowsToPlan(rows: string[][]): PlanRow[] {
  const find = (h: string[], re: RegExp) => h.findIndex((c) => re.test(c.toLowerCase()));
  let col = { mac: -1, name: -1, ip: -1, key: -1 };
  let start = 0;
  const hi = rows.findIndex((r) => r.some((c) => /mac|physical/i.test(c)));
  if (hi >= 0 && hi < 10) {
    const h = rows[hi];
    col = {
      mac: find(h, /mac|physical/),
      name: find(h, /computer|host|pc ?name|device ?name|^name$|system/),
      ip: find(h, /\bip\b|ip ?address|static/),
      key: find(h, /key|licen[cs]e|serial ?no/),
    };
    start = hi + 1;
  }
  const out: PlanRow[] = [];
  for (const r of rows.slice(start)) {
    if (r.every((c) => !c)) continue;
    const pick = (i: number, re?: RegExp) => (i >= 0 ? r[i] ?? '' : re ? r.find((c) => re.test(c)) ?? '' : '');
    const mac = pick(col.mac, MAC_RE);
    const staticIp = pick(col.ip, IP_RE);
    const productKey = pick(col.key, KEY_RE).toUpperCase();
    let hostname = col.name >= 0 ? r[col.name] ?? '' : '';
    if (col.name < 0) {
      hostname = r.find((c) => c && !MAC_RE.test(c) && !IP_RE.test(c) && !KEY_RE.test(c) && /^[A-Za-z0-9-]{1,15}$/.test(c)) ?? '';
    }
    if (!mac && !hostname && !staticIp && !productKey) continue;
    out.push({ mac, hostname: hostname.toUpperCase(), staticIp, productKey });
  }
  return out;
}

export function downloadTemplate() {
  const ws = XLSX.utils.aoa_to_sheet([
    ['MAC address', 'Computer name', 'Static IP', 'Product key'],
    ['38-A7-46-93-3D-F3', 'CAU-ACC-01', '192.168.50.21', 'XXXXX-XXXXX-XXXXX-XXXXX-XXXXX'],
  ]);
  ws['!cols'] = [{ wch: 20 }, { wch: 18 }, { wch: 16 }, { wch: 34 }];
  const wb = XLSX.utils.book_new();
  XLSX.utils.book_append_sheet(wb, ws, 'PCs');
  XLSX.writeFile(wb, 'alpha-os-deployment-pcs.xlsx');
}
