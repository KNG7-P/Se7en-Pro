package main

import (
	"encoding/binary"
	"io"
	"net"
	"net/netip"
	"testing"
	"time"

	"golang.zx2c4.com/wireguard/conn"
)

func TestRelayRecovery(t *testing.T) {
	l, err := net.ListenTCP("tcp4", &net.TCPAddr{IP: net.IPv4(127, 0, 0, 1)})
	if err != nil {
		t.Fatal(err)
	}
	defer l.Close()
	l.SetDeadline(time.Now().Add(6 * time.Second))
	b := bind{outer: l.Addr().String(), peer: netip.MustParseAddrPort("192.0.2.10:443")}
	defer b.Close()
	controls := make(chan net.Conn, 2)
	go func() {
		for i := 0; i < 2; i++ {
			c, e := l.Accept()
			if e != nil {
				return
			}
			defer c.Close()
			c.SetDeadline(time.Now().Add(6 * time.Second))
			var buf [2048]byte
			if _, e = io.ReadFull(c, buf[:3]); e != nil {
				return
			}
			c.Write([]byte{5, 0})
			if _, e = io.ReadFull(c, buf[:10]); e != nil {
				return
			}
			u, e := net.ListenUDP("udp4", &net.UDPAddr{IP: net.IPv4(127, 0, 0, 1)})
			if e != nil {
				return
			}
			defer u.Close()
			u.SetDeadline(time.Now().Add(6 * time.Second))
			c.Write(binary.BigEndian.AppendUint16([]byte{5, 0, 0, 1, 127, 0, 0, 1}, uint16(u.LocalAddr().(*net.UDPAddr).Port)))
			controls <- c
			n, addr, e := u.ReadFromUDP(buf[:])
			if e != nil {
				return
			}
			u.WriteToUDP(buf[:n], addr)
			io.Copy(io.Discard, c)
		}
	}()
	recv, _, err := b.Open(0)
	if err != nil {
		t.Fatal(err)
	}
	ep, _ := b.ParseEndpoint(b.peer.String())
	for i := byte(1); i <= 2; i++ {
		got := make(chan byte, 1)
		go func() {
			buf := [][]byte{make([]byte, 2048)}
			if n, e := recv[0](buf, make([]int, 1), make([]conn.Endpoint, 1)); e == nil && n == 1 {
				got <- buf[0][0]
			}
		}()
		select {
		case c := <-controls:
			until := time.Now().Add(2 * time.Second)
			for {
				b.mu.Lock()
				ready := b.tcp.LocalAddr().String() == c.RemoteAddr().String()
				b.mu.Unlock()
				if ready {
					break
				}
				if time.Now().After(until) {
					t.Fatal("association not published")
				}
				time.Sleep(time.Millisecond)
			}
			if err = b.Send([][]byte{{i}}, ep); err != nil {
				t.Fatal(err)
			}
			select {
			case x := <-got:
				if x != i {
					t.Fatal("stale relay")
				}
			case <-time.After(3 * time.Second):
				t.Fatal("no echo")
			}
			c.Close()
		case <-time.After(4 * time.Second):
			t.Fatal("no relay")
		}
	}
}
