package proto

import (
	"bufio"
	"bytes"
	"crypto/rand"
	"encoding/binary"
	"net"
	"testing"
	"time"
)

func testKey() []byte {
	return DeriveKey([]byte("psk"), []byte("0123456789abcdef"), "test")
}

func TestDeriveKey(t *testing.T) {
	psk := []byte("secret-psk")
	salt := []byte("0123456789abcdef")
	k1 := DeriveKey(psk, salt, "a")
	if !bytes.Equal(k1, DeriveKey(psk, salt, "a")) {
		t.Fatal("DeriveKey not deterministic")
	}
	if len(k1) != 32 {
		t.Fatalf("key len = %d, want 32", len(k1))
	}
	if bytes.Equal(k1, DeriveKey(psk, salt, "b")) {
		t.Fatal("different label must give different key")
	}
	if bytes.Equal(k1, DeriveKey(psk, []byte("ffffffffffffffff"), "a")) {
		t.Fatal("different salt must give different key")
	}
}

func TestFrameRoundTrip(t *testing.T) {
	key := testKey()
	for _, size := range []int{0, 1, 100, 4096, MaxFrame} {
		payload := make([]byte, size)
		rand.Read(payload)
		var buf bytes.Buffer
		if err := WriteFrame(&buf, key, payload); err != nil {
			t.Fatalf("WriteFrame(%d): %v", size, err)
		}
		got, err := ReadFrame(&buf, key)
		if err != nil {
			t.Fatalf("ReadFrame(%d): %v", size, err)
		}
		if !bytes.Equal(got, payload) {
			t.Fatalf("round-trip mismatch at size %d", size)
		}
	}
}

func TestFrameOversize(t *testing.T) {
	if err := WriteFrame(&bytes.Buffer{}, testKey(), make([]byte, MaxFrame+1)); err == nil {
		t.Fatal("oversize payload must be rejected")
	}
}

func TestFrameWrongKey(t *testing.T) {
	var buf bytes.Buffer
	WriteFrame(&buf, testKey(), []byte("hello"))
	wrong := DeriveKey([]byte("other"), []byte("0123456789abcdef"), "test")
	if _, err := ReadFrame(&buf, wrong); err == nil {
		t.Fatal("frame must not open with wrong key")
	}
}

func TestFrameTamper(t *testing.T) {
	key := testKey()
	var buf bytes.Buffer
	WriteFrame(&buf, key, []byte("hello world"))
	b := buf.Bytes()
	b[len(b)-1] ^= 0xFF // портим байт шифртекста/тега
	if _, err := ReadFrame(bytes.NewReader(b), key); err == nil {
		t.Fatal("tampered frame must fail authentication")
	}
}

func TestFrameBadLength(t *testing.T) {
	key := testKey()
	var lb [4]byte
	binary.BigEndian.PutUint32(lb[:], 1) // меньше минимума
	if _, err := ReadFrame(bytes.NewReader(lb[:]), key); err == nil {
		t.Fatal("tiny frame length must be rejected")
	}
	binary.BigEndian.PutUint32(lb[:], 4*MaxFrame+1) // больше максимума
	if _, err := ReadFrame(bytes.NewReader(lb[:]), key); err == nil {
		t.Fatal("huge frame length must be rejected")
	}
}

func TestReplayCache(t *testing.T) {
	rc := NewReplayCache(time.Minute)
	salt := []byte("salt-1")
	if !rc.Seen(salt) {
		t.Fatal("first occurrence must be fresh")
	}
	if rc.Seen(salt) {
		t.Fatal("replayed salt must be detected")
	}
}

func TestHandshakeRoundTrip(t *testing.T) {
	psk := []byte("handshake-psk")
	cConn, sConn := net.Pipe()
	defer cConn.Close()
	defer sConn.Close()
	type res struct {
		out, in []byte
		target  string
		err     error
	}
	ch := make(chan res, 1)
	go func() {
		br := bufio.NewReader(sConn)
		out, in, target, err := ServerHandshake(br, sConn, psk, NewReplayCache(time.Minute))
		ch <- res{out, in, target, err}
	}()
	out, in, err := ClientHandshake(cConn, psk, "example.com:443")
	if err != nil {
		t.Fatalf("ClientHandshake: %v", err)
	}
	r := <-ch
	if r.err != nil {
		t.Fatalf("ServerHandshake: %v", r.err)
	}
	if r.target != "example.com:443" {
		t.Fatalf("target = %q", r.target)
	}
	if !bytes.Equal(out, r.in) || !bytes.Equal(in, r.out) {
		t.Fatal("client/server key directions must be mirrored")
	}
}

func TestHandshakeMultiKey(t *testing.T) {
	keys := []NamedKey{
		{Name: "alice", PSK: []byte("alice-psk-123456")},
		{Name: "bob", PSK: []byte("bob-psk-12345678")},
	}
	cConn, sConn := net.Pipe()
	defer cConn.Close()
	defer sConn.Close()
	type res struct {
		target, name string
		err          error
	}
	ch := make(chan res, 1)
	go func() {
		br := bufio.NewReader(sConn)
		_, _, target, name, err := ServerHandshakeMulti(br, sConn, keys, NewReplayCache(time.Minute))
		ch <- res{target, name, err}
	}()
	if _, _, err := ClientHandshake(cConn, keys[1].PSK, "mail.ru:443"); err != nil {
		t.Fatalf("ClientHandshake: %v", err)
	}
	r := <-ch
	if r.err != nil {
		t.Fatalf("ServerHandshakeMulti: %v", r.err)
	}
	if r.name != "bob" || r.target != "mail.ru:443" {
		t.Fatalf("got name=%q target=%q, want bob/mail.ru:443", r.name, r.target)
	}
}

func TestHandshakeBadMagic(t *testing.T) {
	cConn, sConn := net.Pipe()
	defer cConn.Close()
	defer sConn.Close()
	ch := make(chan error, 1)
	go func() {
		br := bufio.NewReader(sConn)
		_, _, _, err := ServerHandshake(br, sConn, []byte("psk"), NewReplayCache(time.Minute))
		ch <- err
	}()
	// не-VEIL заголовок (например, обычный TLS ClientHello начинается с 0x16)
	junk := make([]byte, HeaderLen)
	junk[0] = 0x16
	cConn.Write(junk)
	if err := <-ch; err != ErrNoMagic {
		t.Fatalf("bad magic: got %v, want ErrNoMagic", err)
	}
}