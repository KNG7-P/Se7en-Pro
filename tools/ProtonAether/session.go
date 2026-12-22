
package main

import (
	"bytes"
	"crypto/ed25519"
	"crypto/rand"
	"crypto/tls"
	"crypto/x509"
	"encoding/base64"
	"encoding/json"
	"encoding/pem"
	"errors"
	"fmt"
	"golang.org/x/sys/windows"
	"io"
	"net/http"
	"net/netip"
	"net/url"
	"os"
	"slices"
	"sort"
	"time"
	"unsafe"
)

type session struct {
	UID, AccessToken, RefreshToken, Certificate string
	Seed                                        []byte
	RefreshTime                                 int64
}
type client struct {
	*session
	http *http.Client
}

func protect(b []byte, encrypt bool) ([]byte, error) {
	if len(b) == 0 || len(b) > 131072 {
		return nil, errors.New("invalid saved session")
	}
	in := windows.DataBlob{Size: uint32(len(b)), Data: &b[0]}
	var out windows.DataBlob
	var err error
	if encrypt {
		err = windows.CryptProtectData(&in, nil, nil, 0, nil, windows.CRYPTPROTECT_UI_FORBIDDEN, &out)
	} else {
		err = windows.CryptUnprotectData(&in, nil, nil, 0, nil, windows.CRYPTPROTECT_UI_FORBIDDEN, &out)
	}
	if err != nil {
		return nil, errors.New("Windows guest storage failed")
	}
	defer windows.LocalFree(windows.Handle(unsafe.Pointer(out.Data)))
	data := unsafe.Slice(out.Data, out.Size)
	defer clear(data)
	return bytes.Clone(data), nil
}

const file = "guest.dpapi"

func (s *session) save() error {
	data, err := json.Marshal(s)
	if err != nil {
		return err
	}
	defer clear(data)
	b, err := protect(data, true)
	if err != nil {
		return err
	}
	f, err := os.CreateTemp(".", "guest-*.tmp")
	if err != nil {
		return err
	}
	defer os.Remove(f.Name())
	_, err = f.Write(b)
	closeErr := f.Close()
	if err != nil {
		return err
	}
	if closeErr != nil {
		return closeErr
	}
	return os.Rename(f.Name(), file)
}

type apiError struct{ http, code int }

func (e apiError) Error() string { return fmt.Sprintf("Proton HTTP %d (code %d)", e.http, e.code) }
func (c *client) call(path string, body, out any) error {
	method := "GET"
	var buf bytes.Buffer
	if body != nil {
		method = "POST"
		if err := json.NewEncoder(&buf).Encode(body); err != nil {
			return err
		}
	}
	req, err := http.NewRequest(method, "https://vpn-api.proton.me"+path, &buf)
	if err != nil {
		return err
	}
	req.Header.Set("Accept", "application/vnd.protonmail.v1+json")
	req.Header.Set("x-pm-appversion", "android-vpn@5.20.74.0+apk")
	req.Header.Set("User-Agent", "ProtonVPN/5.20.74.0 (Android 15; google Pixel 8)")
	req.Header.Set("x-pm-locale", "en")
	if body != nil {
		req.Header.Set("Content-Type", "application/json")
	}
	if c.UID != "" {
		req.Header.Set("x-pm-uid", c.UID)
		req.Header.Set("Authorization", "Bearer "+c.AccessToken)
	}
	res, err := c.http.Do(req)
	if err != nil {
		return errors.New("Proton API unreachable")
	}
	defer res.Body.Close()
	b, err := io.ReadAll(io.LimitReader(res.Body, 32<<20))
	if err != nil {
		return errors.New("Proton response incomplete")
	}
	defer clear(b)
	var meta struct{ Code int }
	json.Unmarshal(b, &meta)
	if res.StatusCode != 200 || meta.Code != 1000 {
		return apiError{res.StatusCode, meta.Code}
	}
	if out != nil && json.Unmarshal(b, out) != nil {
		return errors.New("unexpected Proton response")
	}
	return nil
}
func (c *client) auth(path string, body any) error {
	var t session
	if err := c.call(path, body, &t); err != nil {
		return err
	}
	if t.UID == "" || t.AccessToken == "" || t.RefreshToken == "" {
		return errors.New("incomplete session")
	}
	c.UID, c.AccessToken, c.RefreshToken = t.UID, t.AccessToken, t.RefreshToken
	return nil
}
func (c *client) login() error {
	b, err := os.ReadFile(file)
	if err == nil {
		data, err := protect(b, false)
		if err != nil {
			return err
		}
		defer clear(data)
		if json.Unmarshal(data, c.session) != nil || len(c.Seed) != 32 || c.UID == "" {
			return errors.New("invalid saved guest")
		}
		fmt.Println("Reusing protected Proton guest")
		return nil
	}
	if !errors.Is(err, os.ErrNotExist) {
		return err
	}
	fmt.Println("Requesting Proton guest")
	var hash int64
	weight := int64(1)
	for _, v := range []byte("Pixel 8/google shiba") {
		hash += int64(v) * weight
		weight = weight * 7 % 100000007
	}
	dev := map[string]any{"appLang": "en", "timezone": "UTC", "deviceName": hash, "regionCode": "US", "timezoneOffset": 0, "isJailbreak": false, "preferredContentSize": "1.0", "storageCapacity": 128, "isDarkmodeOn": false, "keyboards": []string{}, "v": "2.0.7"}
	body := map[string]any{"Payload": map[string]any{"vpn-android-v4-challenge-0": dev}}
	if err := c.auth("/auth/v4/sessions", body); err != nil {
		return fmt.Errorf("session: %w", err)
	}
	dev["type"] = "me.proton.core.challenge.data.frame.ChallengeFrame.Device"
	if err := c.auth("/auth/v4/credentialless", body); err != nil {
		return fmt.Errorf("guest: %w", err)
	}
	c.Seed = make([]byte, 32)
	if _, err = rand.Read(c.Seed); err != nil {
		return err
	}
	return c.save()
}
func (c *client) credentials() (tls.Certificate, error) {
	var cert tls.Certificate
	err := c.call("/auth/v4/scopes", nil, nil)
	if e, ok := err.(apiError); ok && e.http == 401 {
		if err = c.auth("/auth/v4/refresh", map[string]string{"UID": c.UID, "RefreshToken": c.RefreshToken, "ResponseType": "token", "GrantType": "refresh_token", "RedirectURI": "http://protonmail.ch"}); err != nil {
			return cert, fmt.Errorf("refresh: %w", err)
		}
		if err = c.save(); err != nil {
			return cert, err
		}
	} else if err != nil {
		return cert, err
	}
	var rights struct {
		VPN        struct{ Status, MaxConnect int }
		Delinquent int
	}
	if err = c.call("/vpn/v2", nil, &rights); err != nil {
		return cert, err
	}
	if rights.VPN.Status != 1 || rights.VPN.MaxConnect < 1 || rights.Delinquent != 0 {
		return cert, errors.New("Proton VPN permission denied")
	}
	key := ed25519.NewKeyFromSeed(c.Seed)
	if c.RefreshTime < time.Now().Unix()+120 || c.Certificate == "" {
		pub, err := x509.MarshalPKIXPublicKey(key.Public())
		if err != nil {
			return cert, err
		}
		var reply struct {
			Certificate string
			RefreshTime int64
		}
		err = c.call("/vpn/v1/certificate", map[string]any{"ClientPublicKey": string(pem.EncodeToMemory(&pem.Block{Type: "PUBLIC KEY", Bytes: pub})), "ClientPublicKeyMode": "EC", "DeviceName": "Se7en", "Mode": "session", "Features": []string{}}, &reply)
		if err != nil {
			return cert, fmt.Errorf("certificate: %w", err)
		}
		c.Certificate, c.RefreshTime = reply.Certificate, reply.RefreshTime
	}
	raw, err := x509.MarshalPKCS8PrivateKey(key)
	if err != nil {
		return cert, err
	}
	cert, err = tls.X509KeyPair([]byte(c.Certificate), pem.EncodeToMemory(&pem.Block{Type: "PRIVATE KEY", Bytes: raw}))
	if err != nil {
		return cert, errors.New("invalid guest certificate")
	}
	return cert, c.save()
}

type peer struct {
	Domain, Label string
	Key           []byte
	addr          netip.AddrPort
	load          int
}

func (c *client) directory() ([]peer, error) {
	var cfg struct {
		DefaultPorts struct{ WireGuard struct{ UDP []uint16 } }
	}
	if err := c.call("/vpn/v2/clientconfig", nil, &cfg); err != nil {
		return nil, err
	}
	var dir struct {
		LogicalServers []struct {
			Tier, Features, Load int
			Status               *int
			Servers              []struct {
				Status                                  int
				EntryIP, Domain, Label, X25519PublicKey string
				EntryPerProtocol                        struct {
					WireGuardUDP *struct {
						IPv4  string
						Ports []uint16
					}
				}
			}
		}
	}
	if err := c.call("/vpn/v2/logicals?WithEntriesForProtocols=WireGuardUDP&WithState=true", nil, &dir); err != nil {
		return nil, err
	}
	var nodes []peer
	for _, l := range dir.LogicalServers {
		if l.Tier != 0 || (l.Status != nil && *l.Status != 1) || l.Features&33 != 0 {
			continue
		}
		for _, s := range l.Servers {
			if s.Status != 1 || s.Domain == "" {
				continue
			}
			host, ports := s.EntryIP, cfg.DefaultPorts.WireGuard.UDP
			if p := s.EntryPerProtocol.WireGuardUDP; p != nil {
				if p.IPv4 != "" {
					host = p.IPv4
				}
				if len(p.Ports) > 0 {
					ports = p.Ports
				}
			}
			ip, e := netip.ParseAddr(host)
			key, kerr := base64.StdEncoding.DecodeString(s.X25519PublicKey)
			if e != nil || !ip.Is4() || !ip.IsGlobalUnicast() || ip.IsPrivate() || kerr != nil || len(key) != 32 || len(ports) == 0 || ports[0] == 0 {
				continue
			}
			nodes = append(nodes, peer{s.Domain, s.Label, key, netip.AddrPortFrom(ip, ports[0]), l.Load})
			break
		}
	}
	sort.SliceStable(nodes, func(i, j int) bool { return nodes[i].load < nodes[j].load })
	nodes = slices.CompactFunc(nodes, func(a, b peer) bool { return a.addr == b.addr })
	if len(nodes) == 0 {
		return nil, errors.New("no available free Proton nodes")
	}
	return nodes, nil
}
func newClient(outer string) *client {
	return &client{&session{}, &http.Client{Timeout: 30 * time.Second, CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }, Transport: &http.Transport{Proxy: http.ProxyURL(&url.URL{Scheme: "socks5", Host: outer})}}}
}
