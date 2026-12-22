package main

import (
	"bytes"
	"context"
	"crypto/sha512"
	"crypto/tls"
	"crypto/x509"
	_ "embed"
	"encoding/binary"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"net/netip"
	"sync"
	"time"

	"golang.zx2c4.com/wireguard/conn"
	"golang.zx2c4.com/wireguard/device"
	"golang.zx2c4.com/wireguard/tun/netstack"
)

//go:embed vpn_ca.pem
var roots []byte

type bind struct {
	outer string
	peer  netip.AddrPort
	mu    sync.Mutex
	tcp   net.Conn
	udp   *net.UDPConn
	stop  chan struct{}
}

func (b *bind) BatchSize() int       { return 1 }
func (b *bind) SetMark(uint32) error { return nil }
func (b *bind) ParseEndpoint(s string) (conn.Endpoint, error) {
	if s != b.peer.String() {
		return nil, errors.New("unexpected peer")
	}
	return &conn.StdNetEndpoint{AddrPort: b.peer}, nil
}
func (b *bind) Close() error {
	b.mu.Lock()
	defer b.mu.Unlock()
	if b.tcp != nil {
		close(b.stop)
		b.tcp.Close()
		b.udp.Close()
		b.tcp = nil
		b.udp = nil
	}
	return nil
}
func (b *bind) Send(bufs [][]byte, ep conn.Endpoint) error {
	b.mu.Lock()
	defer b.mu.Unlock()
	if b.udp == nil {
		return net.ErrClosed
	}
	if ep.DstToString() != b.peer.String() {
		return conn.ErrWrongEndpointType
	}
	for _, buf := range bufs {
		packet := append(socksHeader(b.peer), buf...)
		if _, err := b.udp.Write(packet); err != nil {
			return err
		}
	}
	return nil
}
func socksHeader(addr netip.AddrPort) []byte {
	return binary.BigEndian.AppendUint16(append([]byte{0, 0, 0, 1}, addr.Addr().AsSlice()...), addr.Port())
}
func (b *bind) Open(uint16) ([]conn.ReceiveFunc, uint16, error) {
	b.mu.Lock()
	defer b.mu.Unlock()
	if b.tcp != nil {
		return nil, 0, conn.ErrBindAlreadyOpen
	}
	c, u, err := b.associate()
	if err != nil {
		return nil, 0, err
	}
	stop := make(chan struct{})
	b.tcp, b.udp, b.stop = c, u, stop
	port := uint16(u.LocalAddr().(*net.UDPAddr).Port)
	hdr := socksHeader(b.peer)
	ep := &conn.StdNetEndpoint{AddrPort: b.peer}
	recv := func(bufs [][]byte, sizes []int, eps []conn.Endpoint) (int, error) {
		for {
			n, err := u.Read(bufs[0])
			if err != nil {

				select {
				case <-stop:
					return 0, net.ErrClosed
				default:
				}
				fmt.Println("Aether UDP relay lost, waiting for the outer tunnel")
				c.Close()
				for {
					select {
					case <-stop:
						return 0, net.ErrClosed
					case <-time.After(500 * time.Millisecond):
					}
					next, relay, e := b.associate()
					if e != nil {
						continue
					}
					b.mu.Lock()
					if b.tcp != c {
						b.mu.Unlock()
						next.Close()
						relay.Close()
						return 0, net.ErrClosed
					}
					c, u = next, relay
					b.tcp, b.udp = c, u
					b.mu.Unlock()
					fmt.Println("Aether UDP relay restored, keeping the Proton session")
					break
				}
				continue
			}
			if n <= 10 || !bytes.Equal(hdr, bufs[0][:10]) {
				continue
			}
			sizes[0] = copy(bufs[0], bufs[0][10:n])
			eps[0] = ep
			return 1, nil
		}
	}
	return []conn.ReceiveFunc{recv}, port, nil
}

func (b *bind) associate() (net.Conn, *net.UDPConn, error) {
	c, err := net.DialTimeout("tcp4", b.outer, 5*time.Second)
	if err != nil {
		return nil, nil, err
	}
	ok := false
	defer func() {
		if !ok {
			c.Close()
		}
	}()
	c.SetDeadline(time.Now().Add(4 * time.Second))
	var r [10]byte
	c.Write([]byte{5, 1, 0})
	if _, err = io.ReadFull(c, r[:2]); err != nil || r[0] != 5 || r[1] != 0 {
		return nil, nil, errors.New("SOCKS negotiation failed")
	}
	c.Write([]byte{5, 3, 0, 1, 0, 0, 0, 0, 0, 0})
	if _, err = io.ReadFull(c, r[:]); err != nil || !bytes.Equal(r[:4], []byte{5, 0, 0, 1}) {
		return nil, nil, errors.New("UDP association rejected")
	}
	ip := net.IP(r[4:8])
	port := int(binary.BigEndian.Uint16(r[8:]))
	if (!ip.IsLoopback() && !ip.IsUnspecified()) || port == 0 {
		return nil, nil, errors.New("invalid UDP relay")
	}
	u, err := net.DialUDP("udp4", nil, &net.UDPAddr{IP: net.IPv4(127, 0, 0, 1), Port: port})
	if err != nil {
		return nil, nil, err
	}
	c.SetDeadline(time.Time{})

	ok = true
	go func() { io.Copy(io.Discard, c); u.Close() }()
	return c, u, nil
}

func openTunnel(outer string, seed []byte, p peer) (*device.Device, *netstack.Net, error) {

	tun, network, err := netstack.CreateNetTUN([]netip.Addr{netip.MustParseAddr("10.2.0.2")}, []netip.Addr{netip.MustParseAddr("10.2.0.1")}, 1160)
	if err != nil {
		return nil, nil, err
	}
	d := device.NewDevice(tun, &bind{outer: outer, peer: p.addr}, device.NewLogger(device.LogLevelSilent, ""))
	secret := sha512.Sum512(seed)
	secret[0] &= 248
	secret[31] &= 127
	secret[31] |= 64
	config := fmt.Sprintf("private_key=%x\npublic_key=%x\nendpoint=%s\nallowed_ip=0.0.0.0/0\npersistent_keepalive_interval=20\n", secret[:32], p.Key, p.addr)
	if d.IpcSet(config) != nil || d.Up() != nil {
		d.Close()
		return nil, nil, errors.New("WireGuard over Aether failed")
	}
	return d, network, nil
}
func writeFrame(c net.Conn, v any) error {
	raw, err := json.Marshal(v)
	if err != nil {
		return err
	}
	_, err = c.Write(append(binary.BigEndian.AppendUint32(nil, uint32(len(raw))), raw...))
	return err
}
func status(c net.Conn, label string, initial bool) error {
	c.SetDeadline(time.Now().Add(10 * time.Second))
	if err := writeFrame(c, map[string]any{"status-get": map[string]bool{"features-statistics": false}}); err != nil {
		return err
	}
	for {
		var size uint32
		if err := binary.Read(c, binary.BigEndian, &size); err != nil {
			return fmt.Errorf("reading agent frame: %w", err)
		}
		if size > 32768 {
			return errors.New("invalid agent frame")
		}
		data := make([]byte, size)
		if _, err := io.ReadFull(c, data); err != nil {
			return err
		}
		var reply struct {
			Error  json.RawMessage
			Status struct {
				Reason   json.RawMessage
				State    string
				Features struct {
					Jail     bool
					Bouncing string
				}
			}
		}
		if err := json.Unmarshal(data, &reply); err != nil {
			return errors.New("agent response malformed")
		}
		s := reply.Status
		for _, reason := range []json.RawMessage{reply.Error, s.Reason} {
			if len(reason) == 0 || string(reason) == "null" {
				continue
			}
			var failure struct {
				Code  int
				Final bool
			}
			if json.Unmarshal(reason, &failure) != nil {
				return errors.New("invalid agent response")
			}
			if !failure.Final && (failure.Code == 86104 || failure.Code == 86210) {
				continue
			}
			return fmt.Errorf("Proton agent code %d", failure.Code)
		}
		if len(reply.Error) > 0 && string(reply.Error) != "null" {
			continue
		}
		if (len(s.Reason) == 0 || string(s.Reason) == "null") && s.State == "connected" && !s.Features.Jail && (label == "" || s.Features.Bouncing == label) {
			c.SetDeadline(time.Time{})
			return nil
		}
		if initial && s.State == "connected" && !s.Features.Jail && label != "" && s.Features.Bouncing != label {
			initial = false
			features := map[string]any{"netshield-level": 0, "randomized-nat": false, "split-tcp": false}
			if label != "" {
				features["bouncing"] = label
			}
			if err := writeFrame(c, map[string]any{"features-set": features}); err != nil {
				return err
			}
			if err := writeFrame(c, map[string]any{"status-get": map[string]bool{"features-statistics": false}}); err != nil {
				return err
			}
		}
		if s.State != "jailed" && s.State != "" && s.State != "connecting" && s.State != "connected" {
			return errors.New("guest not authorized")
		}
	}
}
func authorize(n *netstack.Net, cert tls.Certificate, p peer) (net.Conn, error) {
	pool := x509.NewCertPool()
	if !pool.AppendCertsFromPEM(roots) {
		return nil, errors.New("missing Proton CA")
	}
	ctx, cancel := context.WithTimeout(context.Background(), 15*time.Second)
	defer cancel()
	stream, err := n.DialContext(ctx, "tcp4", "10.2.0.1:65432")
	if err != nil {
		return nil, errors.New("Proton peer timeout")
	}
	c := tls.Client(stream, &tls.Config{ServerName: p.Domain, RootCAs: pool, Certificates: []tls.Certificate{cert}, MinVersion: tls.VersionTLS12})
	if err = c.HandshakeContext(ctx); err != nil {
		stream.Close()
		return nil, fmt.Errorf("Proton agent TLS: %w", err)
	}
	err = status(c, p.Label, true)
	if err != nil {
		c.Close()
		return nil, err
	}
	return c, nil
}
