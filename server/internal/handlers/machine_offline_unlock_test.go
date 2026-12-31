package handlers

import "testing"

// The same vectors are checked on the PC side (client.Tests OfflineUnlockTests): both must agree.
func TestOfflineUnlockCodes(t *testing.T) {
	const hash = "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08" // sha256("test")
	for _, tc := range []struct{ six, check, answer string }{
		{"482719", "76", "430681"},
		{"000000", "31", "704648"},
	} {
		if got := OfflineUnlockCheck(hash, tc.six); got != tc.check {
			t.Fatalf("check digits for %s: got %q, want %q", tc.six, got, tc.check)
		}
		if got := OfflineUnlockAnswer(hash, tc.six+tc.check); got != tc.answer {
			t.Fatalf("answer for %s: got %q, want %q", tc.six, got, tc.answer)
		}
	}
	// Another PC gives another answer; upper-case / spaces in the stored hash do not matter.
	other := "a665a45920422f9d417e4867efdc4fb8a04a1f3fff1fa07e998e86f7f7a27ae3"
	req := "482719" + OfflineUnlockCheck(hash, "482719")
	if OfflineUnlockAnswer(hash, req) == OfflineUnlockAnswer(other, req) {
		t.Fatal("two PCs gave the same answer")
	}
	if OfflineUnlockAnswer(" "+"9F86D081884C7D659A2FEAA0C55AD015A3BF4F1B2B0B822CD15D6C15B0F00A08", req) != OfflineUnlockAnswer(hash, req) {
		t.Fatal("hash case / spaces changed the answer")
	}
	if digitsOnly(" 4827-1953 ") != "48271953" {
		t.Fatal("digitsOnly")
	}
}
