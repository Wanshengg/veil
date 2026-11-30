package main

import (
	"testing"

	"veil/internal/geoip"
	"veil/internal/rules"
)

// pickRoute is the single routing decision shared by SOCKS (serve) and the HTTP
// proxy: local -> direct, Russian -> RU exit (when configured), else -> tunnel.
// The HTTP proxy must NOT use rules.Direct (which sends RU straight out the home
// IP); it must match SOCKS so RU destinations leave through the RU exit.
func TestPickRoute(t *testing.T) {
	r := rules.NewRules(true, "", geoip.RU())
	withRU := &cfg{rules: r, ru: &cfg{server: "ru.example:443"}}
	noRU := &cfg{rules: r}
	cases := []struct {
		name   string
		c      *cfg
		target string
		want   routeKind
	}{
		{"localhost -> direct", withRU, "127.0.0.1:8080", routeDirect},
		{"private LAN -> direct", withRU, "192.168.1.1:80", routeDirect},
		{"RU domain -> ru-exit", withRU, "mail.ru:443", routeRU},
		{"RU yandex -> ru-exit", withRU, "yandex.ru:443", routeRU},
		{"foreign -> tunnel", withRU, "example.com:443", routeTunnel},
		{"RU domain, no exit -> tunnel", noRU, "mail.ru:443", routeTunnel},
		{"foreign, no exit -> tunnel", noRU, "example.com:443", routeTunnel},
		{"private, no exit -> direct", noRU, "10.0.0.5:80", routeDirect},
	}
	for _, tc := range cases {
		if got := pickRoute(tc.target, tc.c); got != tc.want {
			t.Errorf("%s: pickRoute(%q) = %v, want %v", tc.name, tc.target, got, tc.want)
		}
	}
}