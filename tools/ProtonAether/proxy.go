package main

import (
	"bytes"
	"context"
	"encoding/binary"
	"errors"
	"io"
	"net"
	"net/netip"
	"strconv"
	"sync"
	"time"

	"golang.zx2c4.com/wireguard/tun/netstack"
)

func target(r io.Reader, kind byte) (string, error) {
	var raw [256]byte
	var host string
	switch kind {
	case 1:
		if _, err := io.ReadFull(r, raw[:4]); err != nil {
			return "", err
		}
		host = net.IP(raw[:4]).String()
	case 3:
		if _, err := io.ReadFull(r, raw[:1]); err != nil {
			return "", err
		}
		n := int(raw[0])
		if _, err := io.ReadFull(r, raw[:n]); err != nil {
			return "", err
		}
		host = string(raw[:n])
	default:
		return "", errors.New("IPv4 only")
	}
	var port uint16
	if err := binary.Read(r, binary.BigEndian, &port); err != nil {
		return "", err
	}
	return net.JoinHostPort(host, strconv.Itoa(int(port))), nil
}

func serve(n *netstack.Net, c net.Conn) {
	defer c.Close()
	c.SetDeadline(time.Now().Add(15 * time.Second))
	var h [256]byte
	if _, err := io.ReadFull(c, h[:2]); err != nil || h[0] != 5 {
		return
	}
	count := int(h[1])
	if _, err := io.ReadFull(c, h[:count]); err != nil || !bytes.Contains(h[:count], []byte{0}) {
		return
	}
	c.Write([]byte{5, 0})
	if _, err := io.ReadFull(c, h[:4]); err != nil || h[0] != 5 || h[2] != 0 {
		return
	}
	dst, err := target(c, h[3])
	if err != nil {
		return
	}
	if h[1] == 3 {
		associate(n, c)
		return
	}
	if h[1] != 1 {
		return
	}
	ctx, cancel := context.WithTimeout(context.Background(), 12*time.Second)
	defer cancel()
	remote, err := n.DialContext(ctx, "tcp4", dst)
	if err != nil {
		c.Write([]byte{5, 4, 0, 1, 0, 0, 0, 0, 0, 0})
		return
	}
	defer remote.Close()
	c.SetDeadline(time.Time{})
	if _, err = c.Write([]byte{5, 0, 0, 1, 0, 0, 0, 0, 0, 0}); err != nil {
		return
	}
	go func() {
		io.Copy(remote, c)
		if w, ok := remote.(interface{ CloseWrite() error }); ok {
			w.CloseWrite()
		} else {
			remote.Close()
		}
	}()
	io.Copy(c, remote)
}

func associate(n *netstack.Net, c net.Conn) {
	u, err := net.ListenUDP("udp4", &net.UDPAddr{IP: net.IPv4(127, 0, 0, 1)})
	if err != nil {
		return
	}
	defer u.Close()
	reply := socksHeader(netip.AddrPortFrom(netip.MustParseAddr("127.0.0.1"), uint16(u.LocalAddr().(*net.UDPAddr).Port)))
	reply[0] = 5
	if _, err = c.Write(reply); err != nil {
		return
	}
	c.SetDeadline(time.Time{})
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	go func() { io.Copy(io.Discard, c); cancel(); u.Close() }()
	var mu sync.Mutex
	flows := map[string]net.Conn{}
	defer func() {
		mu.Lock()
		defer mu.Unlock()
		for _, flow := range flows {
			flow.Close()
		}
	}()
	var source netip.AddrPort
	buf := make([]byte, 65535)
	for {
		size, from, err := u.ReadFromUDPAddrPort(buf)
		if err != nil {
			return
		}
		if !from.Addr().IsLoopback() || size < 7 || !bytes.Equal(buf[:3], []byte{0, 0, 0}) {
			continue
		}
		if !source.IsValid() {
			source = from
		}
		if from != source {
			continue
		}
		r := bytes.NewReader(buf[4:size])
		dst, err := target(r, buf[3])
		if err != nil {
			continue
		}
		mu.Lock()
		flow := flows[dst]
		full := len(flows) >= 128
		mu.Unlock()
		if flow == nil {
			if full {
				continue
			}
			deadline, stop := context.WithTimeout(ctx, 8*time.Second)
			flow, err = n.DialContext(deadline, "udp4", dst)
			stop()
			if err != nil {
				continue
			}
			mu.Lock()
			flows[dst] = flow
			mu.Unlock()
			header := bytes.Clone(buf[:size-r.Len()])
			go func() {
				defer func() { flow.Close(); mu.Lock(); delete(flows, dst); mu.Unlock() }()
				b := make([]byte, 65535)
				copy(b, header)
				for {
					flow.SetReadDeadline(time.Now().Add(90 * time.Second))
					length, e := flow.Read(b[len(header):])
					if e != nil {
						return
					}
					if _, e = u.WriteToUDPAddrPort(b[:len(header)+length], from); e != nil {
						return
					}
				}
			}()
		}
		flow.Write(buf[size-r.Len() : size])
	}
}
