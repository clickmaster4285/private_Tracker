-- 114_backup_full_windows.sql
-- PC Backup now takes the WHOLE PC: Windows itself (C:\Windows — registry hives, drivers, system
-- files) is no longer skipped, only throw-away data is. 108 shipped 'C:\Windows' in the default
-- skip list, so a backup held user files and programs but not the operating system.
--
-- Also skipped from now on (re-created by Windows, or useless in a backup):
--   Windows\Temp, Windows\Prefetch, Windows\SoftwareDistribution\Download  (update download cache)
--   Windows.old, $WINDOWS.~BT, $Windows.~WS                                (old / pending Windows setups)
--   AppData\Local\Microsoft\WindowsApps — app "execution alias" links (notepad.exe, wt.exe …): restic
--   cannot read them ("unsupported file type irregular"), so every backup ended as "partial".
--   MEMORY.DMP / Minidump                                                  (crash dumps)
-- Only the single settings row changes; an admin's own extra patterns stay.

UPDATE org_backup_settings
SET excludes = array_remove(excludes, 'C:\Windows')
            || ARRAY(SELECT x FROM unnest(ARRAY[
                   'C:\Windows\Temp',
                   'C:\Windows\Prefetch',
                   'C:\Windows\SoftwareDistribution\Download',
                   'C:\Windows.old',
                   '$WINDOWS.~BT',
                   '$Windows.~WS',
                   'AppData\Local\Microsoft\WindowsApps',
                   'MEMORY.DMP',
                   'C:\Windows\Minidump'
               ]::TEXT[]) AS x WHERE NOT (x = ANY(excludes))),
    updated_at = NOW()
WHERE id = 1;

ALTER TABLE org_backup_settings ALTER COLUMN excludes SET DEFAULT ARRAY[
    'pagefile.sys', 'hiberfil.sys', 'swapfile.sys', 'DumpStack.log.tmp',
    '$Recycle.Bin', 'System Volume Information', '$WinREAgent', 'Config.Msi',
    'C:\ProgramData\AlphaAITracker',
    'AppData\Local\Temp',
    'AppData\Local\Microsoft\Windows\INetCache',
    'Cache_Data', 'cache2', 'Code Cache', 'GPUCache', 'Service Worker\CacheStorage',
    'node_modules\.cache',
    'C:\Windows\Temp', 'C:\Windows\Prefetch', 'C:\Windows\SoftwareDistribution\Download',
    'C:\Windows.old', '$WINDOWS.~BT', '$Windows.~WS',
    'AppData\Local\Microsoft\WindowsApps', 'MEMORY.DMP', 'C:\Windows\Minidump'
]::TEXT[];
