package netdeploy

import "strings"

// Version3 keeps the first three numbers of a version: "0.0.64.0" → "0.0.64", "v0.0.64" → "0.0.64".
func Version3(v string) string {
	v = strings.TrimPrefix(strings.TrimSpace(v), "v")
	parts := strings.Split(v, ".")
	if len(parts) > 3 {
		parts = parts[:3]
	}
	return strings.Join(parts, ".")
}
