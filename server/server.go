package main

import (
	"crypto/hmac"
	"crypto/rand"
	"crypto/sha256"
	"encoding/binary"
	"encoding/json"
	"errors"
	"io"
	"log"
	"net"
	"net/http"
	"net/netip"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"
	"unicode"
)

type Config struct {
	PIN            string // shared server PIN; empty = open server
	AutoRoom       bool   // quick mode: everyone who connects is put into the one shared room
	MaxFails       int    // wrong PINs from one IP before it is banned
	BanFor         time.Duration
	FailDelay      time.Duration
	Addr           string // host:port used for both TCP and UDP, e.g. ":2846"
	MaxRooms       int
	MaxPerIP       int
	MaxClients     int
	UDPRatePerSec  float64
	UDPRateBurst   float64
	RelayPerSec    float64
	IdleTimeout    time.Duration
	HandshakeTimer time.Duration
}

func DefaultConfig() Config {
	return Config{
		Addr:           ":2846",
		MaxFails:       5,
		BanFor:         10 * time.Minute,
		FailDelay:      1 * time.Second,
		MaxRooms:       500,
		MaxPerIP:       16,
		MaxClients:     4000,
		UDPRatePerSec:  400,
		UDPRateBurst:   800,
		RelayPerSec:    120,
		IdleTimeout:    45 * time.Second,
		HandshakeTimer: 5 * time.Second,
	}
}

type Stats struct {
	UDPIn, UDPOut, UDPDropped atomic.Uint64
	TCPRelays                 atomic.Uint64
	RoomsCreated              atomic.Uint64
}

type Client struct {
	id    uint32
	token uint64
	name  string
	ip    string
	tr    transport

	out       chan []byte
	done      chan struct{}
	closeOnce sync.Once
	dead      atomic.Bool

	udpAddr atomic.Pointer[netip.AddrPort]
	room    atomic.Pointer[Room]
	slot    atomic.Int32

	// touched only by the single UDP read goroutine
	udpTokens float64
	udpLast   time.Time
	// touched only by this client's reader goroutine
	relayTokens float64
	relayLast   time.Time
	dataTokens  float64
	dataLast    time.Time
	lastList    time.Time
}

type Room struct {
	code    string
	name    string
	max     int
	public  bool
	inMatch bool // guarded by mu

	mu    sync.Mutex
	slots [maxSlots]*Client
	host  int

	// copy-on-write snapshot so the UDP fast path never takes a lock
	members atomic.Pointer[[]*Client]
}

type Server struct {
	cfg   Config
	Stats Stats

	tcp *net.TCPListener
	udp *net.UDPConn

	mu      sync.RWMutex
	byToken map[uint64]*Client
	rooms   map[string]*Room
	perIP   map[string]int
	nextID  uint32
	fails   map[string]*failRec

	quit chan struct{}
}

func NewServer(cfg Config) *Server {
	return &Server{
		cfg:     cfg,
		byToken: make(map[uint64]*Client),
		rooms:   make(map[string]*Room),
		perIP:   make(map[string]int),
		fails:   make(map[string]*failRec),
		quit:    make(chan struct{}),
	}
}

// Listen binds TCP then UDP on the same port number.
func (s *Server) Listen() error {
	ta, err := net.ResolveTCPAddr("tcp", s.cfg.Addr)
	if err != nil {
		return err
	}
	s.tcp, err = net.ListenTCP("tcp", ta)
	if err != nil {
		return err
	}
	port := s.tcp.Addr().(*net.TCPAddr).Port
	ua := &net.UDPAddr{IP: ta.IP, Port: port, Zone: ta.Zone}
	s.udp, err = net.ListenUDP("udp", ua)
	if err != nil {
		s.tcp.Close()
		return err
	}
	// Large socket buffers keep bursts from being dropped by the kernel.
	_ = s.udp.SetReadBuffer(4 << 20)
	_ = s.udp.SetWriteBuffer(4 << 20)
	return nil
}

func (s *Server) Port() int { return s.tcp.Addr().(*net.TCPAddr).Port }

func (s *Server) Serve() {
	go s.udpLoop()
	go s.reaper()
	for {
		c, err := s.tcp.AcceptTCP()
		if err != nil {
			select {
			case <-s.quit:
				return
			default:
			}
			log.Printf("accept: %v", err)
			time.Sleep(50 * time.Millisecond)
			continue
		}
		go s.handleTCP(c)
	}
}

func (s *Server) Close() {
	close(s.quit)
	if s.tcp != nil {
		s.tcp.Close()
	}
	if s.udp != nil {
		s.udp.Close()
	}
}

// ServeWebOnly runs the housekeeping for a server that has no raw TCP/UDP listeners (quick mode).
func (s *Server) ServeWebOnly() { s.reaper() }

// HTTPHandler serves /ws (the relay over a WebSocket), /healthz and /stats.
func (s *Server) HTTPHandler() http.Handler {
	mux := http.NewServeMux()
	mux.HandleFunc("/healthz", func(w http.ResponseWriter, _ *http.Request) { w.Write([]byte("ok")) })
	mux.HandleFunc("/stats", func(w http.ResponseWriter, _ *http.Request) {
		clients, rooms := s.Snapshot()
		w.Header().Set("Content-Type", "application/json")
		json.NewEncoder(w).Encode(map[string]any{
			"clients": clients, "rooms": rooms, "udpIn": s.Stats.UDPIn.Load(), "udpOut": s.Stats.UDPOut.Load(),
			"udpDropped": s.Stats.UDPDropped.Load(), "tcpRelays": s.Stats.TCPRelays.Load(),
			"roomsCreated": s.Stats.RoomsCreated.Load(), "protocol": ProtoVersion,
		})
	})
	mux.HandleFunc("/ws", func(w http.ResponseWriter, r *http.Request) {
		ws, err := wsUpgrade(w, r)
		if err != nil {
			return
		}
		// Behind a tunnel/proxy every connection comes from loopback; use the address it reports, if any.
		ip := r.RemoteAddr
		if host, _, err := net.SplitHostPort(ip); err == nil {
			ip = host
		}
		if pip := net.ParseIP(ip); pip != nil && pip.IsLoopback() {
			if fwd := r.Header.Get("Cf-Connecting-Ip"); fwd != "" {
				ip = fwd
			} else if fwd := r.Header.Get("X-Forwarded-For"); fwd != "" {
				ip = strings.TrimSpace(strings.Split(fwd, ",")[0])
			}
		}
		s.serveSession(&wsTransport{w: ws}, ip)
	})
	return mux
}

// ---------------------------------------------------------------- TCP

func (s *Server) handleTCP(raw *net.TCPConn) {
	_ = raw.SetNoDelay(true)
	_ = raw.SetKeepAlive(true)
	ip := raw.RemoteAddr().(*net.TCPAddr).IP.String()
	s.serveSession(&tcpTransport{c: raw}, ip)
}

// serveSession runs one client from handshake to disconnect, whatever the transport.
func (s *Server) serveSession(tr transport, ip string) {
	s.mu.Lock()
	if len(s.byToken) >= s.cfg.MaxClients || s.perIP[ip] >= s.cfg.MaxPerIP {
		s.mu.Unlock()
		tr.close()
		return
	}
	s.perIP[ip]++
	s.mu.Unlock()

	c := &Client{ip: ip, tr: tr, out: make(chan []byte, 256), done: make(chan struct{}), relayLast: time.Now(), relayTokens: s.cfg.RelayPerSec}
	c.slot.Store(-1)
	defer s.dropClient(c)

	if s.isBanned(ip) {
		return
	}

	// The server speaks first: version, whether a PIN is needed, and a fresh nonce for this connection.
	nonce := make([]byte, 16)
	if _, err := rand.Read(nonce); err != nil {
		return
	}
	var ch wbuf
	ch.u8(ProtoVersion)
	if s.cfg.PIN != "" {
		ch.u8(1)
	} else {
		ch.u8(0)
	}
	ch.b = append(ch.b, nonce...)
	if err := tr.writeFrame(frame(sChallenge, ch.b)); err != nil {
		return
	}

	// Handshake must arrive quickly.
	_ = tr.setReadDeadline(time.Now().Add(s.cfg.HandshakeTimer))
	typ, body, err := tr.readFrame()
	if err != nil || typ != cHello {
		return
	}
	r := rbuf{b: body}
	ver := r.u8()
	rawName := r.str()
	macLen := int(r.u8())
	var mac []byte
	if !r.bad && macLen > 0 && macLen <= len(r.b) {
		mac = r.b[:macLen]
	}
	name := sanitizeName(rawName)
	if r.bad || ver != ProtoVersion {
		tr.writeFrame(frame(sError, errPayload("protocol version mismatch: server speaks v"+strconv.Itoa(ProtoVersion)+", update the mod")))
		return
	}
	if s.cfg.PIN != "" && !verifyPIN(s.cfg.PIN, nonce, rawName, mac) {
		banned := s.recordFail(ip)
		time.Sleep(s.cfg.FailDelay) // slows guessing; the connection is also dropped
		msg := "wrong server PIN"
		if banned {
			msg = "too many wrong PINs, this address is blocked for a while"
		}
		tr.writeFrame(frame(sError, errPayload(msg)))
		log.Printf("auth failed from %s (banned=%v)", ip, banned)
		return
	}
	s.clearFails(ip)
	c.name = name

	s.mu.Lock()
	s.nextID++
	c.id = s.nextID
	for {
		c.token = randU64()
		if _, taken := s.byToken[c.token]; !taken && c.token != 0 {
			break
		}
	}
	s.byToken[c.token] = c
	s.mu.Unlock()

	go func() { // writer; exits when the client is dropped
		for {
			select {
			case b := <-c.out:
				if err := tr.writeFrame(b); err != nil {
					tr.close()
					return
				}
			case <-c.done:
				return
			}
		}
	}()

	var w wbuf
	w.u32(c.id)
	w.u64(c.token)
	s.send(c, frame(sWelcome, w.b))

	if s.cfg.AutoRoom {
		s.autoJoin(c)
	}

	for {
		_ = tr.setReadDeadline(time.Now().Add(s.cfg.IdleTimeout))
		typ, body, err = tr.readFrame()
		if err != nil {
			return
		}
		s.handleFrame(c, typ, body)
		if c.dead.Load() {
			return
		}
	}
}

const quickRoomCode = "PLAY"

// autoJoin (quick mode) puts the client into the single shared room, creating it for the first arrival.
func (s *Server) autoJoin(c *Client) {
	s.mu.Lock()
	room := s.rooms[quickRoomCode]
	if room == nil {
		room = &Room{code: quickRoomCode, max: maxSlots, name: "Quick Play"}
		s.rooms[quickRoomCode] = room
		s.Stats.RoomsCreated.Add(1)
	}
	s.mu.Unlock()
	switch s.joinRoom(c, room) {
	case joinFull:
		s.sendErr(c, "the game is full")
	case joinInMatch:
		s.sendErr(c, "that game has already started")
	}
}

func (s *Server) handleFrame(c *Client, typ byte, body []byte) {
	r := rbuf{b: body}
	switch typ {
	case cPing:
		s.send(c, frame(sPong, r.rest()))

	case cData:
		payload := r.rest()
		if len(payload) == 0 || len(payload) > maxUDPPacket {
			return
		}
		now := time.Now()
		if c.dataLast.IsZero() {
			c.dataLast = now
			c.dataTokens = s.cfg.UDPRateBurst
		}
		c.dataTokens += now.Sub(c.dataLast).Seconds() * s.cfg.UDPRatePerSec
		if c.dataTokens > s.cfg.UDPRateBurst {
			c.dataTokens = s.cfg.UDPRateBurst
		}
		c.dataLast = now
		if c.dataTokens < 1 {
			s.Stats.UDPDropped.Add(1)
			return
		}
		c.dataTokens--
		if room := c.room.Load(); room != nil {
			s.fanout(room, c, int(c.slot.Load()), payload)
		}

	case cCreateRoom:
		max := int(r.u8())
		if max < 2 {
			max = 2
		}
		if max > maxSlots {
			max = maxSlots
		}
		if c.room.Load() != nil {
			s.sendErr(c, "already in a room")
			return
		}
		s.mu.Lock()
		if len(s.rooms) >= s.cfg.MaxRooms {
			s.mu.Unlock()
			s.sendErr(c, "server is full, try again later")
			return
		}
		var code string
		for {
			code = randCode()
			if _, exists := s.rooms[code]; !exists {
				break
			}
		}
		room := &Room{code: code, max: max, name: c.name + "'s lobby"}
		if r.Remaining() >= 1 {
			room.public = r.u8() != 0
			if n := sanitizeName(r.str()); !r.bad && len(body) > 2 && n != "Player" {
				room.name = n
			}
		}
		s.rooms[code] = room
		s.mu.Unlock()
		s.Stats.RoomsCreated.Add(1)
		s.joinRoom(c, room)

	case cSetStatus:
		flags := r.u8()
		room := c.room.Load()
		if room == nil || r.bad {
			return
		}
		room.mu.Lock()
		isHost := room.slots[room.host] == c
		if isHost {
			room.inMatch = flags&1 != 0
		}
		room.mu.Unlock()
		if isHost {
			s.broadcastState(room)
		}

	case cListRooms:
		now := time.Now()
		if now.Sub(c.lastList) < 400*time.Millisecond {
			return
		}
		c.lastList = now
		s.sendRoomList(c)

	case cJoinRoom:
		code := strings.ToUpper(strings.TrimSpace(r.str()))
		if r.bad {
			return
		}
		if c.room.Load() != nil {
			s.sendErr(c, "already in a room")
			return
		}
		s.mu.RLock()
		room := s.rooms[code]
		s.mu.RUnlock()
		if room == nil {
			s.sendErr(c, "no room with code "+code)
			return
		}
		switch s.joinRoom(c, room) {
		case joinFull:
			s.sendErr(c, "room is full")
		case joinInMatch:
			s.sendErr(c, "that lobby is already in a match")
		}

	case cLeaveRoom:
		s.leaveRoom(c, "left")

	case cRelay:
		target := r.u8()
		payload := r.rest()
		if r.bad || len(payload) == 0 {
			return
		}
		// token bucket
		now := time.Now()
		c.relayTokens += now.Sub(c.relayLast).Seconds() * s.cfg.RelayPerSec
		if c.relayTokens > s.cfg.RelayPerSec*2 {
			c.relayTokens = s.cfg.RelayPerSec * 2
		}
		c.relayLast = now
		if c.relayTokens < 1 {
			return
		}
		c.relayTokens--

		room := c.room.Load()
		if room == nil {
			return
		}
		var w wbuf
		w.u8(byte(c.slot.Load()))
		w.b = append(w.b, payload...)
		f := frame(sRelayFrom, w.b)
		members := *room.members.Load()
		for _, m := range members {
			if m == c {
				continue
			}
			if target != targetAll && int(m.slot.Load()) != int(target) {
				continue
			}
			s.send(m, f)
		}
		s.Stats.TCPRelays.Add(1)
	}
}

type joinResult int

const (
	joinOK joinResult = iota
	joinFull
	joinInMatch
)

func (s *Server) joinRoom(c *Client, room *Room) joinResult {
	room.mu.Lock()
	if room.inMatch {
		room.mu.Unlock()
		return joinInMatch
	}
	slot := -1
	for i := 0; i < room.max; i++ {
		if room.slots[i] == nil {
			slot = i
			break
		}
	}
	if slot < 0 {
		room.mu.Unlock()
		return joinFull
	}
	room.slots[slot] = c
	c.slot.Store(int32(slot))
	c.room.Store(room)
	hostless := true
	for i := 0; i < maxSlots; i++ {
		if i != slot && room.slots[i] != nil {
			hostless = false
		}
	}
	if hostless {
		room.host = slot
	}
	room.publishLocked()
	room.mu.Unlock()
	s.broadcastState(room)
	return joinOK
}

func (s *Server) leaveRoom(c *Client, reason string) {
	room := c.room.Swap(nil)
	if room == nil {
		return
	}
	room.mu.Lock()
	slot := int(c.slot.Load())
	if slot >= 0 && slot < maxSlots && room.slots[slot] == c {
		room.slots[slot] = nil
	}
	c.slot.Store(-1)
	remaining := 0
	first := -1
	for i := 0; i < maxSlots; i++ {
		if room.slots[i] != nil {
			remaining++
			if first < 0 {
				first = i
			}
		}
	}
	if remaining > 0 && room.slots[room.host] == nil {
		room.host = first // host migration: lowest remaining slot
	}
	room.publishLocked()
	room.mu.Unlock()

	if remaining == 0 {
		s.mu.Lock()
		if s.rooms[room.code] == room {
			delete(s.rooms, room.code)
		}
		s.mu.Unlock()
	} else {
		s.broadcastState(room)
	}
	if !c.dead.Load() {
		var w wbuf
		w.str(reason)
		s.send(c, frame(sRoomLeft, w.b))
	}
}

func (r *Room) publishLocked() {
	list := make([]*Client, 0, maxSlots)
	for i := 0; i < maxSlots; i++ {
		if r.slots[i] != nil {
			list = append(list, r.slots[i])
		}
	}
	r.members.Store(&list)
}

func (s *Server) broadcastState(room *Room) {
	room.mu.Lock()
	type entry struct {
		slot int
		name string
	}
	var entries []entry
	for i := 0; i < maxSlots; i++ {
		if room.slots[i] != nil {
			entries = append(entries, entry{i, room.slots[i].name})
		}
	}
	host, max := room.host, room.max
	var flags byte
	if room.public {
		flags |= 1
	}
	if room.inMatch {
		flags |= 2
	}
	members := *room.members.Load()
	room.mu.Unlock()

	for _, m := range members {
		var w wbuf
		w.str(room.code)
		w.u8(byte(m.slot.Load()))
		w.u8(byte(host))
		w.u8(byte(max))
		w.u8(flags)
		w.str(room.name)
		w.u8(byte(len(entries)))
		for _, e := range entries {
			w.u8(byte(e.slot))
			w.str(e.name)
		}
		s.send(m, frame(sRoomState, w.b))
	}
}

// fanout delivers realtime data from one member to every other member: as a UDP packet for those with a bound
// UDP path, or as a data frame over the WebSocket for those without one.
func (s *Server) fanout(room *Room, from *Client, slot int, payload []byte) {
	var wsFrame []byte
	for _, m := range *room.members.Load() {
		if m == from {
			continue
		}
		if dst := m.udpAddr.Load(); dst != nil && s.udp != nil {
			pkt := make([]byte, 0, 2+len(payload))
			pkt = append(pkt, uData, byte(slot))
			pkt = append(pkt, payload...)
			s.udp.WriteToUDPAddrPort(pkt, *dst)
			s.Stats.UDPOut.Add(1)
		} else if m.tr != nil && m.tr.isWS() {
			if wsFrame == nil {
				var w wbuf
				w.u8(byte(slot))
				w.b = append(w.b, payload...)
				wsFrame = frame(sData, w.b)
			}
			s.send(m, wsFrame)
			s.Stats.UDPOut.Add(1)
		}
	}
}

func (s *Server) sendRoomList(c *Client) {
	s.mu.RLock()
	rooms := make([]*Room, 0, len(s.rooms))
	for _, r := range s.rooms {
		if r.public {
			rooms = append(rooms, r)
		}
	}
	s.mu.RUnlock()

	var w wbuf
	count := 0
	w.u8(0)
	for _, r := range rooms {
		if count >= 40 {
			break
		}
		r.mu.Lock()
		players := 0
		for i := 0; i < maxSlots; i++ {
			if r.slots[i] != nil {
				players++
			}
		}
		var flags byte
		if r.inMatch {
			flags |= 1
		}
		name, max, code := r.name, r.max, r.code
		r.mu.Unlock()
		if players == 0 {
			continue
		}
		w.str(code)
		w.str(name)
		w.u8(byte(players))
		w.u8(byte(max))
		w.u8(flags)
		count++
	}
	w.b[0] = byte(count)
	s.send(c, frame(sRoomList, w.b))
}

func (s *Server) send(c *Client, b []byte) {
	if c.dead.Load() {
		return
	}
	select {
	case c.out <- b:
	default:
		// Peer isn't draining its socket. Cut it loose rather than block everyone.
		log.Printf("client %d (%s) send queue full, dropping", c.id, c.name)
		c.tr.close()
	}
}

func (s *Server) sendErr(c *Client, msg string) { s.send(c, frame(sError, errPayload(msg))) }

func errPayload(msg string) []byte { var w wbuf; w.str(msg); return w.b }

func (s *Server) dropClient(c *Client) {
	c.closeOnce.Do(func() {
		c.dead.Store(true)
		s.leaveRoom(c, "disconnected")
		s.mu.Lock()
		if c.token != 0 {
			delete(s.byToken, c.token)
		}
		if s.perIP[c.ip]--; s.perIP[c.ip] <= 0 {
			delete(s.perIP, c.ip)
		}
		s.mu.Unlock()
		c.tr.close()
		close(c.done)
	})
}

// ---------------------------------------------------------------- PIN auth

type failRec struct {
	n     int
	until time.Time // ban expiry (zero = not banned)
	last  time.Time
}

// verifyPIN checks mac == HMAC-SHA256(PIN, nonce || name) in constant time.
func verifyPIN(pin string, nonce []byte, name string, mac []byte) bool {
	if len(mac) != sha256.Size {
		return false
	}
	return hmac.Equal(mac, computeMAC(pin, nonce, name))
}

func computeMAC(pin string, nonce []byte, name string) []byte {
	h := hmac.New(sha256.New, []byte(pin))
	h.Write(nonce)
	h.Write([]byte(name))
	return h.Sum(nil)
}

func (s *Server) isBanned(ip string) bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	f := s.fails[ip]
	return f != nil && time.Now().Before(f.until)
}

// recordFail counts a wrong PIN and reports whether the IP just got banned.
func (s *Server) recordFail(ip string) bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	f := s.fails[ip]
	now := time.Now()
	if f == nil || now.Sub(f.last) > s.cfg.BanFor {
		f = &failRec{}
		s.fails[ip] = f
	}
	f.n++
	f.last = now
	if f.n >= s.cfg.MaxFails {
		f.until = now.Add(s.cfg.BanFor)
		return true
	}
	return false
}

func (s *Server) clearFails(ip string) {
	s.mu.Lock()
	delete(s.fails, ip)
	s.mu.Unlock()
}

func readFrame(r io.Reader) (typ byte, body []byte, err error) {
	var hdr [2]byte
	if _, err = io.ReadFull(r, hdr[:]); err != nil {
		return
	}
	n := int(binary.LittleEndian.Uint16(hdr[:]))
	if n < 1 || n > maxFrame {
		return 0, nil, errors.New("bad frame length")
	}
	buf := make([]byte, n)
	if _, err = io.ReadFull(r, buf); err != nil {
		return
	}
	return buf[0], buf[1:], nil
}

// ---------------------------------------------------------------- UDP

func (s *Server) udpLoop() {
	buf := make([]byte, 2048)
	out := make([]byte, 2048)
	for {
		n, addr, err := s.udp.ReadFromUDPAddrPort(buf)
		if err != nil {
			select {
			case <-s.quit:
				return
			default:
			}
			continue
		}
		if n < 9 || n > maxUDPPacket {
			continue
		}
		s.Stats.UDPIn.Add(1)
		token := binary.LittleEndian.Uint64(buf[:8])
		kind := buf[8]

		s.mu.RLock()
		c := s.byToken[token]
		s.mu.RUnlock()
		if c == nil {
			continue
		}

		// token bucket per client
		now := time.Now()
		if c.udpLast.IsZero() {
			c.udpLast = now
			c.udpTokens = s.cfg.UDPRateBurst
		}
		c.udpTokens += now.Sub(c.udpLast).Seconds() * s.cfg.UDPRatePerSec
		if c.udpTokens > s.cfg.UDPRateBurst {
			c.udpTokens = s.cfg.UDPRateBurst
		}
		c.udpLast = now
		if c.udpTokens < 1 {
			s.Stats.UDPDropped.Add(1)
			continue
		}
		c.udpTokens--

		switch kind {
		case uBind:
			a := addr
			c.udpAddr.Store(&a)
			s.udp.WriteToUDPAddrPort([]byte{uBind}, addr)

		case uPing:
			p := buf[9:n]
			if len(p) > 16 {
				p = p[:16]
			}
			out[0] = uPing
			copy(out[1:], p)
			s.udp.WriteToUDPAddrPort(out[:1+len(p)], addr)

		case uData:
			cur := c.udpAddr.Load()
			if cur == nil || *cur != addr {
				continue // must BIND first; also stops spoofed redirection
			}
			room := c.room.Load()
			if room == nil {
				continue
			}
			s.fanout(room, c, int(c.slot.Load()), buf[9:n])
		}
	}
}

// reaper clears UDP bindings of idle rooms etc. (kept simple: TCP idle timeout
// already disconnects dead clients, which frees their rooms.)
func (s *Server) reaper() {
	t := time.NewTicker(30 * time.Second)
	defer t.Stop()
	for {
		select {
		case <-s.quit:
			return
		case <-t.C:
			s.mu.RLock()
			log.Printf("stats: clients=%d rooms=%d udpIn=%d udpOut=%d dropped=%d relays=%d",
				len(s.byToken), len(s.rooms), s.Stats.UDPIn.Load(), s.Stats.UDPOut.Load(),
				s.Stats.UDPDropped.Load(), s.Stats.TCPRelays.Load())
			s.mu.RUnlock()
		}
	}
}

// ---------------------------------------------------------------- helpers

func randU64() uint64 {
	var b [8]byte
	if _, err := rand.Read(b[:]); err != nil {
		panic(err)
	}
	return binary.LittleEndian.Uint64(b[:])
}

func randCode() string {
	var b [roomCodeLen]byte
	rand.Read(b[:])
	out := make([]byte, roomCodeLen)
	for i := range out {
		out[i] = roomCodeAlphab[int(b[i])%len(roomCodeAlphab)]
	}
	return string(out)
}

func sanitizeName(n string) string {
	var sb strings.Builder
	for _, r := range n {
		if unicode.IsPrint(r) && r != '\n' && r != '\r' {
			sb.WriteRune(r)
		}
		if sb.Len() >= maxNameLen {
			break
		}
	}
	out := strings.TrimSpace(sb.String())
	if out == "" {
		out = "Player"
	}
	return out
}

func (s *Server) Snapshot() (clients, rooms int) {
	s.mu.RLock()
	defer s.mu.RUnlock()
	return len(s.byToken), len(s.rooms)
}
