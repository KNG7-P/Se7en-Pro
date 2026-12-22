package main

import (
	"errors"
	"fmt"
	"io"
	"net"
	"os"
	"strconv"
	"time"
)

func run() error {
	if len(os.Args) != 2 {
		return errors.New("missing Aether port")
	}
	port, e := strconv.ParseUint(os.Args[1], 10, 16)
	if e != nil || port == 0 {
		return errors.New("invalid Aether port")
	}
	outer := "127.0.0.1:" + os.Args[1]
	c := newClient(outer)
	if e = c.login(); e != nil {
		return e
	}
	fmt.Println("Checking guest certificate and free servers")
	cert, e := c.credentials()
	if e != nil {
		return e
	}
	nodes, e := c.directory()
	if e != nil {
		return e
	}
	c.http.CloseIdleConnections()
	for i, p := range nodes[:min(len(nodes), 4)] {
		fmt.Printf("Connecting to Proton via UDP (attempt %d)\n", i+1)
		d, n, err := openTunnel(outer, c.Seed, p)
		if err != nil {
			return err
		}
		agent, err := authorize(n, cert, p)
		if err != nil {
			fmt.Printf("Proton peer or agent unavailable (%v)\n", err)
			d.Close()
			continue
		}
		defer d.Close()
		defer agent.Close()
		l, err := net.Listen("tcp4", "127.0.0.1:0")
		if err != nil {
			return err
		}
		defer l.Close()
		fmt.Println("READY", l.Addr().(*net.TCPAddr).Port)
		done := make(chan error, 1)
		go func() {
			slots := make(chan struct{}, 512)
			for {
				conn, err := l.Accept()
				if err != nil {
					done <- err
					return
				}
				select {
				case slots <- struct{}{}:
					go func() { defer func() { <-slots }(); serve(n, conn) }()
				default:
					conn.Close()
				}
			}
		}()
		tick := time.NewTicker(25 * time.Second)
		defer tick.Stop()
		for {
			select {
			case <-done:
				return errors.New("private listener stopped")
			case <-tick.C:
				if err = status(agent, p.Label, false); err != nil {
					return fmt.Errorf("Proton agent disconnected: %w", err)
				}
			}
		}
	}
	return errors.New("no authorized Proton exit available")
}
func main() {

	go func() { io.Copy(io.Discard, os.Stdin); os.Exit(0) }()
	if err := run(); err != nil {
		fmt.Println("ERROR", err)
		os.Exit(1)
	}
}
