package repository

import "testing"

func TestCIISEmployeeID(t *testing.T) {
	cases := []struct {
		prefix string
		digits int
		src    string
		want   string
	}{
		{"CIIS-", 4, "1", "CIIS-0001"},
		{"CIIS-", 4, "42", "CIIS-0042"},
		{"CIIS-", 4, "9999", "CIIS-9999"},
		{"CIIS-", 4, "12345", "CIIS-12345"},
		{"CIIS-", 0, "7", "CIIS-7"},
		{"CIIS-", 4, "abc", "CIIS-abc"},
	}
	for _, c := range cases {
		if got := ciisEmployeeID(c.prefix, c.digits, c.src); got != c.want {
			t.Errorf("ciisEmployeeID(%q,%d,%q) = %q, want %q", c.prefix, c.digits, c.src, got, c.want)
		}
	}
}
