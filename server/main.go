package main

import (
	"log"
	"net/http"
	"os"
	"strconv"
	"time"
)

func envInt(key string, def int) int {
	if v := os.Getenv(key); v != "" {
		if n, err := strconv.Atoi(v); err == nil {
			return n
		}
	}
	return def
}

func main() {
	// `bfrelay -healthcheck` is used by the Docker HEALTHCHECK (the image has no shell/curl).
	if len(os.Args) > 1 && os.Args[1] == "-healthcheck" {
		resp, err := http.Get("http://127.0.0.1:" + strconv.Itoa(envInt("HTTP_PORT", 8080)) + "/healthz")
		if err != nil || resp.StatusCode != 200 {
			os.Exit(1)
		}
		os.Exit(0)
	}

	cfg := DefaultConfig()
	port := envInt("PORT", 2846)
	cfg.Addr = ":" + strconv.Itoa(port)
	cfg.PIN = os.Getenv("SERVER_PIN")
	cfg.MaxRooms = envInt("MAX_ROOMS", cfg.MaxRooms)
	cfg.MaxClients = envInt("MAX_CLIENTS", cfg.MaxClients)
	cfg.MaxPerIP = envInt("MAX_PER_IP", cfg.MaxPerIP)

	quick := os.Getenv("QUICK") == "1"
	switch {
	case quick:
		// the shared PIN is part of the code the host hands out; its length is the host's choice
	case cfg.PIN == "":
		log.Printf("WARNING: SERVER_PIN is not set, anyone who can reach this port can use the relay")
	case len(cfg.PIN) < 6:
		log.Printf("WARNING: SERVER_PIN is short (%d chars); use 8 or more", len(cfg.PIN))
	default:
		log.Printf("server PIN required (%d chars)", len(cfg.PIN))
	}

	if quick {
		// Quick Play: no raw TCP/UDP at all. Everyone arrives over a WebSocket (through a tunnel) and is
		// placed in one shared room. The tunnel reports each visitor's real address, so the per-address
		// limits and the wrong-PIN lockout still work; the lockout is just shorter.
		cfg.AutoRoom = true
		cfg.MaxPerIP = 64
		cfg.MaxFails = 8
		cfg.BanFor = 2 * time.Minute
		log.Printf("quick mode: PIN required=%v", cfg.PIN != "")
	}

	s := NewServer(cfg)
	if !quick {
		if err := s.Listen(); err != nil {
			log.Fatalf("listen: %v", err)
		}
		log.Printf("bf-relay listening on TCP+UDP :%d", s.Port())
	}

	httpPort := envInt("HTTP_PORT", 8080)
	if httpPort > 0 {
		addr := ":" + strconv.Itoa(httpPort)
		if quick {
			addr = "127.0.0.1:" + strconv.Itoa(httpPort) // only the local tunnel client may reach it
		}
		go func() {
			log.Printf("http/websocket endpoint on %s (/ws, /healthz)", addr)
			if err := http.ListenAndServe(addr, s.HTTPHandler()); err != nil {
				log.Fatalf("http: %v", err)
			}
		}()
	}
	if quick {
		s.ServeWebOnly()
		return
	}
	s.Serve()
}
