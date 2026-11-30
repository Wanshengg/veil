//go:build windows

package main

import "testing"

// tunGuardRollback решает, откатывать ли маршруты в direct при неудаче TUN.
// Kill switch (failClosed) запрещает откат: трафик остаётся заблокированным,
// чтобы домашний IP не утёк напрямую. Без kill switch — удобный откат в прокси.
func TestTunGuardRollback(t *testing.T) {
	cases := []struct {
		name       string
		failClosed bool
		want       bool
	}{
		{"kill switch on keeps routes blocked", true, false},
		{"kill switch off falls back to direct", false, true},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			if got := tunGuardRollback(tc.failClosed); got != tc.want {
				t.Fatalf("tunGuardRollback(%v) = %v, want %v", tc.failClosed, got, tc.want)
			}
		})
	}
}