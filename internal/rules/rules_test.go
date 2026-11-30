package rules

import (
	"os"
	"path/filepath"
	"testing"

	"veil/internal/geoip"
)

func TestPrivate(t *testing.T) {
	r := NewRules(true, "", nil)
	priv := []string{
		"127.0.0.1", "10.0.0.1", "192.168.1.1", "172.16.0.1", "169.254.1.1",
		"::1", "fe80::1", "fc00::1", "localhost",
		"192.168.1.1:8080", "[fe80::1]:443",
	}
	for _, h := range priv {
		if !r.Private(h) {
			t.Errorf("Private(%q) = false, want true", h)
		}
	}
	for _, h := range []string{"8.8.8.8", "example.com", "1.1.1.1"} {
		if r.Private(h) {
			t.Errorf("Private(%q) = true, want false", h)
		}
	}
}

func TestRussian(t *testing.T) {
	r := NewRules(true, "", geoip.RU())
	for _, h := range []string{"mail.ru", "yandex.ru", "foo.su", "site.xn--p1ai", "vk.com.ru"} {
		if !r.Russian(h) {
			t.Errorf("Russian(%q) = false, want true", h)
		}
	}
	if r.Russian("example.com") {
		t.Error("example.com must not be RU")
	}
	// geo выключен — IP не матчится даже если в базе
	r2 := NewRules(false, "", geoip.RU())
	if r2.Russian("8.8.8.8") {
		t.Error("geo disabled but IP matched")
	}
}

func TestDirectUnion(t *testing.T) {
	r := NewRules(true, "", geoip.RU())
	for _, h := range []string{"127.0.0.1", "mail.ru", "example.com", "8.8.8.8"} {
		want := r.Private(h) || r.Russian(h)
		if r.Direct(h) != want {
			t.Errorf("Direct(%q) != Private||Russian", h)
		}
	}
	if !r.Direct("mail.ru") {
		t.Error("RU destination must be direct")
	}
	if r.Direct("example.com") {
		t.Error("foreign destination must not be direct")
	}
}

func TestDirectDisabled(t *testing.T) {
	r := NewRules(false, "", nil)
	if r.Direct("mail.ru") || r.Direct("127.0.0.1") {
		t.Error("direct disabled but matched")
	}
}

// extraFile — это ПУТЬ К ФАЙЛУ со списком суффиксов/CIDR (не строка).
func TestExtraFile(t *testing.T) {
	dir := t.TempDir()
	p := filepath.Join(dir, "extra.txt")
	content := "# comment\nmycorp.com\n.internal.net\n203.0.113.0/24\n"
	if err := os.WriteFile(p, []byte(content), 0o600); err != nil {
		t.Fatal(err)
	}
	r := NewRules(true, p, nil)
	if !r.Russian("host.mycorp.com") {
		t.Error("extra domain suffix not matched")
	}
	if !r.Russian("a.internal.net") {
		t.Error("second extra suffix not matched")
	}
	if !r.Direct("203.0.113.7") {
		t.Error("extra CIDR not honored by Direct")
	}
}

func TestHostOf(t *testing.T) {
	cases := map[string]string{
		"example.com:443": "example.com",
		"[::1]:443":       "::1",
		"example.com":     "example.com",
		"fe80::1":         "fe80::1",
		"fc00::1":         "fc00::1",
		"2001:db8::1":     "2001:db8::1",
	}
	for in, want := range cases {
		if got := hostOf(in); got != want {
			t.Errorf("hostOf(%q) = %q, want %q", in, got, want)
		}
	}
}