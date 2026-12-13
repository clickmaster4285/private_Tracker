package handlers

// OS Deployment: vendor driver packages installed on each new PC's first start.
//
// Put the vendor's driver packages (Lenovo *.exe, Inno Setup) in PXE_DRIVERS_DIR (default
// media/pxe/drivers) and unpack each with innoextract into <PXE_SOURCE_DIR>/alpha-drivers/<name>/.
// Windows PE adds them to the new Windows with DISM before its first start (dismDriverLines);
// the first start reports the result per package (driverReportLines), shown live on the page.
//
// Optional drivers.txt in the same folder, one line per package:
//
//	name.exe | /S /quiet | Intel graphics    custom silent switches (empty = default) and a display name
//	name.exe | skip                          keep the file but do not install it
//	# comment
//
// Progress is reported to the server before and after each package
// (GET /api/v1/pxe/r/:token?status=drivers&n=&i=&cur=&last=&code=) and shown live on the page.
//
// Default switches: /VERYSILENT /SUPPRESSMSGBOXES /NORESTART (Lenovo "…us14cmp.exe" packages).

import (
	"bufio"
	"net/http"
	"os"
	"path/filepath"
	"regexp"
	"sort"
	"strconv"
	"strings"

	"github.com/labstack/echo/v4"
)

const defaultDriverArgs = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART"

// Plain names only: they go unescaped into a URL and a .cmd file (a space would become %20,
// which cmd.exe reads as a variable). Copies like "pkg (1).exe" are therefore ignored too.
var driverNameRe = regexp.MustCompile(`^[A-Za-z0-9][A-Za-z0-9._-]{0,120}\.(exe|EXE|msi|MSI)$`)

// Switches may not contain characters cmd.exe would interpret.
var driverArgsRe = regexp.MustCompile(`^[A-Za-z0-9 /=:._\\-]{0,200}$`)

type driverPkg struct {
	Name  string
	Args  string
	Label string // display name ("" = file name)
	Size  int64
}

// driverPackages lists the packages to install, in name order (skipped / unsafe names left out).
func (h *OSDeployHandler) driverPackages() []driverPkg {
	dir := h.cfg.DriversDir
	if dir == "" {
		return nil
	}
	ents, err := os.ReadDir(dir)
	if err != nil {
		return nil
	}
	args, labels := map[string]string{}, map[string]string{}
	if f, err := os.Open(filepath.Join(dir, "drivers.txt")); err == nil {
		sc := bufio.NewScanner(f)
		for sc.Scan() {
			line := strings.TrimSpace(sc.Text())
			if line == "" || strings.HasPrefix(line, "#") {
				continue
			}
			parts := strings.SplitN(line, "|", 3)
			if len(parts) < 2 {
				continue
			}
			n := strings.ToLower(strings.TrimSpace(parts[0]))
			args[n] = strings.TrimSpace(parts[1])
			if len(parts) == 3 {
				labels[n] = strings.TrimSpace(parts[2])
			}
		}
		f.Close()
	}
	var out []driverPkg
	for _, e := range ents {
		if e.IsDir() || !driverNameRe.MatchString(e.Name()) {
			continue
		}
		a, custom := args[strings.ToLower(e.Name())]
		if strings.EqualFold(a, "skip") {
			continue
		}
		if !custom || a == "" {
			a = defaultDriverArgs
		}
		if strings.HasSuffix(strings.ToLower(e.Name()), ".msi") && !custom {
			a = "/qn /norestart"
		}
		if !driverArgsRe.MatchString(a) {
			continue
		}
		info, err := e.Info()
		if err != nil || info.Size() == 0 {
			continue
		}
		out = append(out, driverPkg{Name: e.Name(), Args: a, Label: labels[strings.ToLower(e.Name())], Size: info.Size()})
	}
	sort.Slice(out, func(i, j int) bool { return strings.ToLower(out[i].Name) < strings.ToLower(out[j].Name) })
	return out
}

// dismDriverLines is the install.cmd (Windows PE) part that adds every package's drivers to the
// new Windows with DISM, before its first start. The packages were unpacked on the server into
// <share>\alpha-drivers\<package name without .exe>\ (innoextract). Each result ("name exitcode")
// goes to %T%\ProgramData\AlphaDeploy\drivers.txt for SetupComplete.cmd to report.
// Running the vendor installers at first start instead hung (Lenovo packages wait for input).
func dismDriverLines(pkgs []driverPkg) []string {
	if len(pkgs) == 0 {
		return nil
	}
	lines := []string{
		`mkdir "%T%\ProgramData\AlphaDeploy" >nul 2>&1`,
		`del /f /q "%T%\ProgramData\AlphaDeploy\drivers.txt" >nul 2>&1`,
		`echo Adding ` + strconv.Itoa(len(pkgs)) + ` driver packages to the new Windows...`,
	}
	for _, p := range pkgs {
		lines = append(lines, `call :adddrv `+strings.TrimSuffix(strings.TrimSuffix(p.Name, ".exe"), ".EXE"))
	}
	return lines
}

// driverReportLines is the SetupComplete.cmd part that reports the DISM results (drivers.txt).
func driverReportLines(pkgs []driverPkg) []string {
	if len(pkgs) == 0 {
		return nil
	}
	return []string{
		`set DN=` + strconv.Itoa(len(pkgs)),
		`set /a DI=0`,
		`if exist "%DIR%\drivers.txt" for /f "usebackq tokens=1,2" %%a in ("%DIR%\drivers.txt") do call :drvrep %%a %%b`,
		`if not exist "%DIR%\drivers.txt" curl.exe -s -m 15 -o nul "%BASE%/api/v1/pxe/r/%TOKEN%?status=drivers&n=%DN%&i=0"`,
	}
}

// driverLabel is the display name of a package ("" = unknown file).
func (h *OSDeployHandler) driverLabel(name string) string {
	for _, p := range h.driverPackages() {
		if strings.EqualFold(p.Name, name) {
			if p.Label != "" {
				return p.Label
			}
			return p.Name
		}
	}
	return name
}

// reportDrivers stores one progress report from SetupComplete.cmd (status=drivers).
// i = packages finished so far; cur = the package starting now; last/code = the one just finished.
func (h *OSDeployHandler) reportDrivers(c echo.Context, row *deployRow) error {
	n, err1 := strconv.Atoi(c.QueryParam("n"))
	i, err2 := strconv.Atoi(c.QueryParam("i"))
	if err1 != nil || err2 != nil || n < 1 || n > 200 || i < 0 || i > n {
		return c.NoContent(http.StatusBadRequest)
	}
	cur, last := c.QueryParam("cur"), c.QueryParam("last")
	if cur != "" && !driverNameRe.MatchString(cur) || last != "" && !driverNameRe.MatchString(last) {
		return c.NoContent(http.StatusBadRequest)
	}
	failed := ""
	if code := c.QueryParam("code"); last != "" && code != "" {
		n, err := strconv.Atoi(code)
		if err != nil {
			return c.NoContent(http.StatusBadRequest)
		}
		if !driverCodeOK(n) {
			failed = last + ":" + code
		}
	}
	_, err := h.pool.Exec(c.Request().Context(), `UPDATE os_deploy_pcs SET
		drivers_total = $2, drivers_done = $3, drivers_current = $4,
		drivers_failed = CASE WHEN $3 = 0 AND $4 <> '' THEN ''
		                      WHEN $5 = '' THEN drivers_failed
		                      WHEN drivers_failed = '' THEN $5 ELSE drivers_failed || ',' || $5 END,
		drivers_updated_at = NOW(), last_seen_at = NOW(), updated_at = NOW()
		WHERE id = $1`, row.ID, n, i, cur, failed)
	if err != nil {
		return c.NoContent(http.StatusInternalServerError)
	}
	return c.String(http.StatusOK, "ok")
}
