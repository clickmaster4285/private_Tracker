package middleware

import "testing"

func TestAuditAction(t *testing.T) {
	cases := []struct{ method, route, want string }{
		{"POST", "/api/v1/employees", "create"},
		{"PUT", "/api/v1/employees/:id", "update"},
		{"DELETE", "/api/v1/machines/:id", "delete"},
		{"POST", "/api/v1/machines/:id/uninstall", "uninstall"},
		{"POST", "/api/v1/auth/logout", "logout"},
		{"GET", "/api/v1/employees/export", "export"},
		{"POST", "/api/v1/machines/stop-siren-all", "stop-siren-all"},
	}
	for _, c := range cases {
		if got := auditAction(c.method, c.route); got != c.want {
			t.Errorf("auditAction(%s %s) = %q, want %q", c.method, c.route, got, c.want)
		}
	}
}

func TestShouldAudit(t *testing.T) {
	cases := []struct {
		method, route string
		want          bool
	}{
		{"GET", "/api/v1/employees", false},
		{"GET", "/api/v1/employees/export", true},
		{"POST", "/api/v1/auth/activity", false},
		{"POST", "/api/v1/control-room/sessions/:id/heartbeat", false},
		{"DELETE", "/api/v1/machines/:id", true},
		{"POST", "/healthz", false},
	}
	for _, c := range cases {
		if got := shouldAudit(c.method, c.route); got != c.want {
			t.Errorf("shouldAudit(%s %s) = %v, want %v", c.method, c.route, got, c.want)
		}
	}
	if auditCategory("/api/v1/machines/:id/uninstall") != "machines" {
		t.Error("category")
	}
}
