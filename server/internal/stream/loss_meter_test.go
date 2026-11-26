package stream

import (
	"testing"
	"time"
)

func TestLossMeter(t *testing.T) {
	t0 := time.Unix(0, 0)
	m := newLossMeter(2 * time.Second)
	seq := uint16(65530) // crosses the 16-bit wrap
	// 100 packets, every 10th missing, over just under 2 s.
	for i := 0; i < 100; i++ {
		if i%10 != 9 {
			if _, ok := m.add(seq, t0.Add(time.Duration(i)*15*time.Millisecond)); ok {
				t.Fatal("window ended early")
			}
		}
		seq++
	}
	pct, ok := m.add(seq, t0.Add(2100*time.Millisecond))
	if !ok {
		t.Fatal("window did not end")
	}
	// expected 101 (incl. the closing packet), received 91 → ~9.9 %
	if pct < 9 || pct > 11 {
		t.Fatalf("loss = %.2f%%, want ~10%%", pct)
	}
	// Next window: no loss, with one reordered packet.
	for i := 0; i < 50; i++ {
		s := seq + 1 + uint16(i)
		if i == 10 {
			s = seq + 1 + 11
		} else if i == 11 {
			s = seq + 1 + 10
		}
		m.add(s, t0.Add(2200*time.Millisecond+time.Duration(i)*30*time.Millisecond))
	}
	pct, ok = m.add(seq+51, t0.Add(4300*time.Millisecond))
	if !ok || pct != 0 {
		t.Fatalf("clean window: ok=%v loss=%.2f", ok, pct)
	}
}
