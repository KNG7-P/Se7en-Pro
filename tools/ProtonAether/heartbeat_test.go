package main

import (
	"encoding/binary"
	"io"
	"net"
	"testing"
)

func TestAgentRequiresFreshConfirmation(t *testing.T) {
	for _, final := range []bool{true, false} {
		a, b := net.Pipe()
		go func() {
			defer b.Close()
			var size uint32
			binary.Read(b, binary.BigEndian, &size)
			io.CopyN(io.Discard, b, int64(size))
			writeFrame(b, map[string]any{"error": map[string]any{"code": 86210, "final": final}})
			writeFrame(b, map[string]any{"status": map[string]any{"state": "connected"}})
		}()
		err := status(a, "", false)
		a.Close()
		if (err != nil) != final {
			t.Fatal("unexpected control result", final, err)
		}
	}
}
