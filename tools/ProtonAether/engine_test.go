package main

import (
	"bytes"
	"encoding/binary"
	"io"
	"net"
	"net/netip"
	"testing"
)

func TestGuestStorage(t *testing.T) {
	raw := []byte("temporary guest data")
	protected, err := protect(raw, true)
	if err != nil || bytes.Contains(protected, raw) {
		t.Fatal("not protected")
	}
	got, err := protect(protected, false)
	if err != nil || !bytes.Equal(got, raw) {
		t.Fatal("DPAPI roundtrip")
	}
}
func TestChainBoundary(t *testing.T) {
	b := bind{peer: netip.MustParseAddrPort("192.0.2.10:443")}
	if _, err := b.ParseEndpoint("192.0.2.11:443"); err == nil {
		t.Fatal("wrong peer accepted")
	}
	if e, err := b.ParseEndpoint(b.peer.String()); err != nil || b.Send([][]byte{{1}}, e) == nil {
		t.Fatal("missing association must fail closed")
	}
	h := socksHeader(b.peer)
	if dst, err := target(bytes.NewReader(h[4:]), h[3]); err != nil || dst != b.peer.String() {
		t.Fatal("UDP target mismatch")
	}
	if _, err := target(bytes.NewReader([]byte{10, 65}), 3); err == nil {
		t.Fatal("truncated domain accepted")
	}
}
func TestAgent(t *testing.T) {
	for _, test := range []struct {
		state, label string
		jail, ok     bool
	}{
		{"connected", "0", false, true}, {"connected", "1", false, false}, {"connected", "0", true, false}, {"hard-jailed", "0", false, false},
	} {
		a, b := net.Pipe()
		go func() {
			defer b.Close()
			var length uint32
			binary.Read(b, binary.BigEndian, &length)
			io.CopyN(io.Discard, b, int64(length))
			writeFrame(b, map[string]any{"status": map[string]any{"state": test.state, "features": map[string]any{"bouncing": test.label, "jail": test.jail}}})
		}()
		err := status(a, "0", false)
		a.Close()
		if (err == nil) != test.ok {
			t.Errorf("incorrect authorization %+v", test)
		}
	}
}
