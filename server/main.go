package main

import (
	"encoding/json"
	"log"
	"net/http"
	"os"
	"strconv"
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

	switch {
	case cfg.PIN == "":
		log.Printf("WARNING: SERVER_PIN is not set, anyone who can reach this port can use the relay")
	case len(cfg.PIN) < 6:
		log.Printf("WARNING: SERVER_PIN is short (%d chars); use 8 or more", len(cfg.PIN))
	default:
		log.Printf("server PIN required (%d chars)", len(cfg.PIN))
	}

	s := NewServer(cfg)
	if err := s.Listen(); err != nil {
		log.Fatalf("listen: %v", err)
	}
	log.Printf("bf-relay listening on TCP+UDP :%d", s.Port())

	// HTTP health endpoint for Coolify / load balancers. Not used by the game.
	httpPort := envInt("HTTP_PORT", 8080)
	mux := http.NewServeMux()
	mux.HandleFunc("/healthz", func(w http.ResponseWriter, _ *http.Request) { w.Write([]byte("ok")) })
	mux.HandleFunc("/stats", func(w http.ResponseWriter, _ *http.Request) {
		clients, rooms := s.Snapshot()
		w.Header().Set("Content-Type", "application/json")
		json.NewEncoder(w).Encode(map[string]any{
			"clients":      clients,
			"rooms":        rooms,
			"udpIn":        s.Stats.UDPIn.Load(),
			"udpOut":       s.Stats.UDPOut.Load(),
			"udpDropped":   s.Stats.UDPDropped.Load(),
			"tcpRelays":    s.Stats.TCPRelays.Load(),
			"roomsCreated": s.Stats.RoomsCreated.Load(),
			"protocol":     ProtoVersion,
		})
	})
	if httpPort > 0 {
		go func() {
			log.Printf("health endpoint on :%d/healthz", httpPort)
			if err := http.ListenAndServe(":"+strconv.Itoa(httpPort), mux); err != nil {
				log.Printf("http: %v", err)
			}
		}()
	}
	s.Serve()
}
