package main

import (
	"encoding/binary"
	"net"
	"strconv"
	"testing"
	"time"
)

// ---- tiny test client -------------------------------------------------

type tc struct {
	t     *testing.T
	tcp   net.Conn
	udp   *net.UDPConn
	id    uint32
	token uint64
	slot  int
	host  int
	code  string
	flags byte
	lobby string
	names map[int]string
}

func startServer(t *testing.T, mut func(*Config)) *Server {
	cfg := DefaultConfig()
	cfg.Addr = "127.0.0.1:0"
	if mut != nil {
		mut(&cfg)
	}
	s := NewServer(cfg)
	if err := s.Listen(); err != nil {
		t.Fatal(err)
	}
	go s.Serve()
	t.Cleanup(s.Close)
	return s
}

func dial(t *testing.T, s *Server, name string, version byte) *tc {
	return dialPIN(t, s, name, version, "")
}

// dialPIN performs the real handshake: read the server's challenge, answer with an HMAC if a PIN is given.
func dialPIN(t *testing.T, s *Server, name string, version byte, pin string) *tc {
	c, err := net.Dial("tcp", "127.0.0.1:"+strconv.Itoa(s.Port()))
	if err != nil {
		t.Fatal(err)
	}
	x := &tc{t: t, tcp: c, slot: -1, names: map[int]string{}}
	t.Cleanup(func() { c.Close() })
	c.SetReadDeadline(time.Now().Add(2 * time.Second))
	typ, body, err := readFrame(c)
	if err != nil || typ != sChallenge {
		t.Fatalf("expected challenge first, got type=%d err=%v", typ, err)
	}
	nonce := body[2:18]
	var w wbuf
	w.u8(version)
	w.str(name)
	if pin != "" {
		mac := computeMAC(pin, nonce, name)
		w.u8(byte(len(mac)))
		w.b = append(w.b, mac...)
	} else {
		w.u8(0)
	}
	c.Write(frame(cHello, w.b))
	return x
}

func (x *tc) expect(typ byte) []byte {
	x.t.Helper()
	x.tcp.SetReadDeadline(time.Now().Add(2 * time.Second))
	for {
		got, body, err := readFrame(x.tcp)
		if err != nil {
			x.t.Fatalf("waiting for type %d: %v", typ, err)
		}
		if got == typ {
			return body
		}
		if got == sRoomState {
			x.parseState(body)
		}
		if got == sError && typ != sError {
			r := rbuf{b: body}
			x.t.Fatalf("unexpected server error: %s", r.str())
		}
	}
}

func (x *tc) parseState(body []byte) {
	r := rbuf{b: body}
	x.code = r.str()
	x.slot = int(r.u8())
	x.host = int(r.u8())
	_ = r.u8() // max
	x.flags = r.u8()
	x.lobby = r.str()
	n := int(r.u8())
	x.names = map[int]string{}
	for i := 0; i < n; i++ {
		s := int(r.u8())
		x.names[s] = r.str()
	}
}

func (x *tc) state() { x.t.Helper(); x.parseState(x.expect(sRoomState)) }

func (x *tc) welcome() {
	x.t.Helper()
	b := x.expect(sWelcome)
	x.id = binary.LittleEndian.Uint32(b)
	x.token = binary.LittleEndian.Uint64(b[4:])
}

func (x *tc) create(max byte) { x.tcp.Write(frame(cCreateRoom, []byte{max})); x.state() }

func (x *tc) createPublic(max byte, name string) {
	var w wbuf
	w.u8(max)
	w.u8(1)
	w.str(name)
	x.tcp.Write(frame(cCreateRoom, w.b))
	x.state()
}

type listed struct {
	code, name          string
	players, max, flags byte
}

func (x *tc) list() []listed {
	x.t.Helper()
	time.Sleep(450 * time.Millisecond) // server throttles list requests per client
	x.tcp.Write(frame(cListRooms, nil))
	r := rbuf{b: x.expect(sRoomList)}
	n := int(r.u8())
	var out []listed
	for i := 0; i < n; i++ {
		out = append(out, listed{code: r.str(), name: r.str(), players: r.u8(), max: r.u8(), flags: r.u8()})
	}
	return out
}
func (x *tc) join(code string) {
	var w wbuf
	w.str(code)
	x.tcp.Write(frame(cJoinRoom, w.b))
}

func (x *tc) bindUDP(s *Server) {
	x.t.Helper()
	u, err := net.DialUDP("udp", nil, &net.UDPAddr{IP: net.IPv4(127, 0, 0, 1), Port: s.Port()})
	if err != nil {
		x.t.Fatal(err)
	}
	x.udp = u
	x.t.Cleanup(func() { u.Close() })
	pkt := binary.LittleEndian.AppendUint64(nil, x.token)
	pkt = append(pkt, uBind)
	u.Write(pkt)
	buf := make([]byte, 64)
	u.SetReadDeadline(time.Now().Add(2 * time.Second))
	n, err := u.Read(buf)
	if err != nil || n != 1 || buf[0] != uBind {
		x.t.Fatalf("bind ack failed: n=%d err=%v", n, err)
	}
}

func (x *tc) sendUDP(payload []byte) {
	pkt := binary.LittleEndian.AppendUint64(nil, x.token)
	pkt = append(pkt, uData)
	pkt = append(pkt, payload...)
	x.udp.Write(pkt)
}

func (x *tc) readUDP(timeout time.Duration) (from int, payload []byte, ok bool) {
	buf := make([]byte, 2048)
	x.udp.SetReadDeadline(time.Now().Add(timeout))
	n, err := x.udp.Read(buf)
	if err != nil || n < 2 || buf[0] != uData {
		return 0, nil, false
	}
	return int(buf[1]), append([]byte(nil), buf[2:n]...), true
}

// ---- tests ------------------------------------------------------------

func TestRoomLifecycleAndHostMigration(t *testing.T) {
	s := startServer(t, nil)
	a := dial(t, s, "Alice", ProtoVersion)
	a.welcome()
	a.create(4)
	if a.slot != 0 || a.host != 0 || len(a.code) != 4 {
		t.Fatalf("bad create state: slot=%d host=%d code=%q", a.slot, a.host, a.code)
	}

	b := dial(t, s, "Bob", ProtoVersion)
	b.welcome()
	b.join(a.code)
	b.state()
	if b.slot != 1 || b.names[0] != "Alice" || b.names[1] != "Bob" {
		t.Fatalf("bob state wrong: slot=%d names=%v", b.slot, b.names)
	}
	a.state() // alice sees bob join
	if len(a.names) != 2 {
		t.Fatalf("alice should see 2 players, got %v", a.names)
	}

	// Lowercase code with whitespace must work.
	c := dial(t, s, "Cy", ProtoVersion)
	c.welcome()
	c.join(" " + string([]byte{a.code[0] | 0x20, a.code[1] | 0x20, a.code[2] | 0x20, a.code[3] | 0x20}) + " ")
	c.state()
	if c.slot != 2 {
		t.Fatalf("cy slot=%d want 2", c.slot)
	}
	a.state()
	b.state()

	// Host (alice) disconnects: host migrates to lowest remaining slot (bob = 1).
	a.tcp.Close()
	b.state()
	if b.host != 1 || len(b.names) != 2 {
		t.Fatalf("expected host migration to slot 1, got host=%d names=%v", b.host, b.names)
	}
	// Freed slot 0 is reused by the next joiner.
	d := dial(t, s, "Dee", ProtoVersion)
	d.welcome()
	d.join(b.code)
	d.state()
	if d.slot != 0 {
		t.Fatalf("freed slot should be reused, got %d", d.slot)
	}
}

func TestRoomFullAndUnknown(t *testing.T) {
	s := startServer(t, nil)
	a := dial(t, s, "A", ProtoVersion)
	a.welcome()
	a.create(2)
	b := dial(t, s, "B", ProtoVersion)
	b.welcome()
	b.join(a.code)
	b.state()

	c := dial(t, s, "C", ProtoVersion)
	c.welcome()
	c.join(a.code)
	r := rbuf{b: c.expect(sError)}
	if got := r.str(); got != "room is full" {
		t.Fatalf("got %q", got)
	}
	c.join("ZZZZ")
	r = rbuf{b: c.expect(sError)}
	if got := r.str(); got == "" {
		t.Fatal("expected unknown-room error")
	}
}

func TestVersionMismatchRejected(t *testing.T) {
	s := startServer(t, nil)
	a := dial(t, s, "Old", 99)
	a.tcp.SetReadDeadline(time.Now().Add(2 * time.Second))
	typ, _, err := readFrame(a.tcp)
	if err != nil || typ != sError {
		t.Fatalf("want error frame, got typ=%d err=%v", typ, err)
	}
}

func TestTCPRelayBroadcastAndTargeted(t *testing.T) {
	s := startServer(t, nil)
	a := dial(t, s, "A", ProtoVersion)
	a.welcome()
	a.create(4)
	b := dial(t, s, "B", ProtoVersion)
	b.welcome()
	b.join(a.code)
	b.state()
	c := dial(t, s, "C", ProtoVersion)
	c.welcome()
	c.join(a.code)
	c.state()

	a.tcp.Write(frame(cRelay, append([]byte{targetAll}, []byte("hello all")...)))
	for _, x := range []*tc{b, c} {
		body := x.expect(sRelayFrom)
		if body[0] != 0 || string(body[1:]) != "hello all" {
			t.Fatalf("bad relay: %v", body)
		}
	}
	// Targeted at slot 2 (C) only.
	a.tcp.Write(frame(cRelay, append([]byte{2}, []byte("just c")...)))
	body := c.expect(sRelayFrom)
	if string(body[1:]) != "just c" {
		t.Fatalf("c got %q", body[1:])
	}
	b.tcp.SetReadDeadline(time.Now().Add(150 * time.Millisecond))
	for {
		typ, body, err := readFrame(b.tcp)
		if err != nil {
			break
		}
		if typ == sRelayFrom && string(body[1:]) == "just c" {
			t.Fatal("B must not receive a message targeted at C")
		}
	}
}

func TestUDPForwardingAndIsolation(t *testing.T) {
	s := startServer(t, nil)
	a := dial(t, s, "A", ProtoVersion)
	a.welcome()
	a.create(4)
	b := dial(t, s, "B", ProtoVersion)
	b.welcome()
	b.join(a.code)
	b.state()
	// Separate room that must never see this traffic.
	x := dial(t, s, "X", ProtoVersion)
	x.welcome()
	x.create(4)
	a.bindUDP(s)
	b.bindUDP(s)
	x.bindUDP(s)

	a.sendUDP([]byte("state-1"))
	from, p, ok := b.readUDP(time.Second)
	if !ok || from != 0 || string(p) != "state-1" {
		t.Fatalf("b did not receive a's packet: ok=%v from=%d p=%q", ok, from, p)
	}
	if _, _, ok := a.readUDP(100 * time.Millisecond); ok {
		t.Fatal("sender must not receive its own packet")
	}
	if _, _, ok := x.readUDP(100 * time.Millisecond); ok {
		t.Fatal("other room leaked traffic")
	}
}

func TestUDPSpoofedSourceIgnored(t *testing.T) {
	s := startServer(t, nil)
	a := dial(t, s, "A", ProtoVersion)
	a.welcome()
	a.create(4)
	b := dial(t, s, "B", ProtoVersion)
	b.welcome()
	b.join(a.code)
	b.state()
	a.bindUDP(s)
	b.bindUDP(s)

	// An attacker who learned A's token but sends from another socket must not inject.
	evil, _ := net.DialUDP("udp", nil, &net.UDPAddr{IP: net.IPv4(127, 0, 0, 1), Port: s.Port()})
	defer evil.Close()
	pkt := binary.LittleEndian.AppendUint64(nil, a.token)
	pkt = append(pkt, uData)
	pkt = append(pkt, []byte("forged")...)
	evil.Write(pkt)
	if _, _, ok := b.readUDP(150 * time.Millisecond); ok {
		t.Fatal("forged packet from unbound address was forwarded")
	}
}

func TestUDPRateLimit(t *testing.T) {
	s := startServer(t, func(c *Config) { c.UDPRatePerSec = 10; c.UDPRateBurst = 20 })
	a := dial(t, s, "A", ProtoVersion)
	a.welcome()
	a.create(4)
	b := dial(t, s, "B", ProtoVersion)
	b.welcome()
	b.join(a.code)
	b.state()
	a.bindUDP(s)
	b.bindUDP(s)
	for i := 0; i < 200; i++ {
		a.sendUDP([]byte{byte(i)})
	}
	time.Sleep(200 * time.Millisecond)
	got := 0
	for {
		if _, _, ok := b.readUDP(50 * time.Millisecond); !ok {
			break
		}
		got++
	}
	if got >= 100 || got == 0 {
		t.Fatalf("rate limiter should pass a burst but not everything: got %d of 200", got)
	}
	if s.Stats.UDPDropped.Load() == 0 {
		t.Fatal("expected dropped counter > 0")
	}
}

func TestUDPPing(t *testing.T) {
	s := startServer(t, nil)
	a := dial(t, s, "A", ProtoVersion)
	a.welcome()
	a.bindUDP(s)
	pkt := binary.LittleEndian.AppendUint64(nil, a.token)
	pkt = append(pkt, uPing, 1, 2, 3, 4)
	a.udp.Write(pkt)
	buf := make([]byte, 64)
	a.udp.SetReadDeadline(time.Now().Add(time.Second))
	n, err := a.udp.Read(buf)
	if err != nil || n != 5 || buf[0] != uPing || buf[4] != 4 {
		t.Fatalf("bad pong: n=%d err=%v %v", n, err, buf[:n])
	}
}

func TestMaxPerIP(t *testing.T) {
	s := startServer(t, func(c *Config) { c.MaxPerIP = 2 })
	a := dial(t, s, "A", ProtoVersion)
	a.welcome()
	b := dial(t, s, "B", ProtoVersion)
	b.welcome()
	c, err := net.Dial("tcp", "127.0.0.1:"+strconv.Itoa(s.Port()))
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	c.SetReadDeadline(time.Now().Add(time.Second))
	if _, _, err := readFrame(c); err == nil {
		t.Fatal("third connection from same IP should be refused before any handshake")
	}
}

// ---- benchmark: relay latency + throughput on loopback -----------------

func BenchmarkUDPRelayRoundTrip(b *testing.B) {
	t := &testing.T{}
	_ = t
	cfg := DefaultConfig()
	cfg.Addr = "127.0.0.1:0"
	cfg.UDPRatePerSec = 1e9
	cfg.UDPRateBurst = 1e9
	s := NewServer(cfg)
	if err := s.Listen(); err != nil {
		b.Fatal(err)
	}
	go s.Serve()
	defer s.Close()

	mk := func(name string) *tc {
		c, _ := net.Dial("tcp", "127.0.0.1:"+strconv.Itoa(s.Port()))
		x := &tc{t: nil, tcp: c, slot: -1, names: map[int]string{}}
		var w wbuf
		w.u8(ProtoVersion)
		w.str(name)
		c.Write(frame(cHello, w.b))
		_, body, _ := readFrame(c)
		x.token = binary.LittleEndian.Uint64(body[4:])
		return x
	}
	a, c := mk("A"), mk("B")
	a.tcp.Write(frame(cCreateRoom, []byte{4}))
	_, body, _ := readFrame(a.tcp)
	r := rbuf{b: body}
	code := r.str()
	var w wbuf
	w.str(code)
	c.tcp.Write(frame(cJoinRoom, w.b))
	for _, x := range []*tc{a, c} {
		u, _ := net.DialUDP("udp", nil, &net.UDPAddr{IP: net.IPv4(127, 0, 0, 1), Port: s.Port()})
		x.udp = u
		pkt := binary.LittleEndian.AppendUint64(nil, x.token)
		pkt = append(pkt, uBind)
		u.Write(pkt)
		buf := make([]byte, 16)
		u.SetReadDeadline(time.Now().Add(time.Second))
		u.Read(buf)
	}
	payload := make([]byte, 64)
	pkt := binary.LittleEndian.AppendUint64(nil, a.token)
	pkt = append(pkt, uData)
	pkt = append(pkt, payload...)
	buf := make([]byte, 2048)
	b.ResetTimer()
	for i := 0; i < b.N; i++ {
		a.udp.Write(pkt)
		c.udp.SetReadDeadline(time.Now().Add(time.Second))
		if _, err := c.udp.Read(buf); err != nil {
			b.Fatal(err)
		}
	}
}

func TestPublicLobbyListAndInMatchLock(t *testing.T) {
	s := startServer(t, nil)
	host := dial(t, s, "Hana", ProtoVersion)
	host.welcome()
	host.createPublic(4, "Hana's Dojo")
	if host.flags&1 == 0 || host.lobby != "Hana's Dojo" {
		t.Fatalf("lobby should be public and named: flags=%d lobby=%q", host.flags, host.lobby)
	}

	priv := dial(t, s, "Pat", ProtoVersion)
	priv.welcome()
	priv.create(4) // private
	if priv.flags&1 != 0 {
		t.Fatal("rooms are private by default")
	}

	viewer := dial(t, s, "Vee", ProtoVersion)
	viewer.welcome()
	rooms := viewer.list()
	if len(rooms) != 1 || rooms[0].code != host.code || rooms[0].name != "Hana's Dojo" || rooms[0].players != 1 || rooms[0].max != 4 {
		t.Fatalf("list should show exactly the public room: %+v", rooms)
	}

	// host flags the lobby as in a match: listed as such, and joining is refused
	host.tcp.Write(frame(cSetStatus, []byte{1}))
	host.state()
	if host.flags&2 == 0 {
		t.Fatal("state should report match in progress")
	}
	if got := viewer.list(); len(got) != 1 || got[0].flags&1 == 0 {
		t.Fatalf("list should flag in-match: %+v", got)
	}
	viewer.join(host.code)
	r := rbuf{b: viewer.expect(sError)}
	if msg := r.str(); msg != "that lobby is already in a match" {
		t.Fatalf("unexpected error %q", msg)
	}

	// a non-host can't flip the flag
	late := dial(t, s, "Lou", ProtoVersion)
	late.welcome()
	host.tcp.Write(frame(cSetStatus, []byte{0}))
	host.state()
	late.join(host.code)
	late.state()
	late.tcp.Write(frame(cSetStatus, []byte{1}))
	time.Sleep(100 * time.Millisecond)
	if got := viewer.list(); got[0].flags&1 != 0 {
		t.Fatal("non-host must not be able to mark the room in-match")
	}

	// room disappears from the list when empty
	host.tcp.Close()
	late.tcp.Close()
	time.Sleep(200 * time.Millisecond)
	if got := viewer.list(); len(got) != 0 {
		t.Fatalf("empty room should vanish from list: %+v", got)
	}
}

func TestPINRequired(t *testing.T) {
	s := startServer(t, func(c *Config) { c.PIN = "correct horse"; c.FailDelay = 10 * time.Millisecond })

	ok := dialPIN(t, s, "Good", ProtoVersion, "correct horse")
	ok.welcome() // accepted

	bad := dialPIN(t, s, "Bad", ProtoVersion, "wrong pin")
	bad.tcp.SetReadDeadline(time.Now().Add(2 * time.Second))
	typ, body, err := readFrame(bad.tcp)
	if err != nil || typ != sError {
		t.Fatalf("wrong PIN must get an error frame, got type=%d err=%v", typ, err)
	}
	r := rbuf{b: body}
	if m := r.str(); m != "wrong server PIN" {
		t.Fatalf("message=%q", m)
	}

	none := dialPIN(t, s, "Nopin", ProtoVersion, "")
	none.tcp.SetReadDeadline(time.Now().Add(2 * time.Second))
	if typ, _, _ := readFrame(none.tcp); typ != sError {
		t.Fatalf("missing PIN must be rejected, got type=%d", typ)
	}
}

func TestPINMacIsBoundToNonceAndName(t *testing.T) {
	a := computeMAC("pin", []byte("nonce-nonce-0001"), "Zed")
	if !verifyPIN("pin", []byte("nonce-nonce-0001"), "Zed", a) {
		t.Fatal("valid mac rejected")
	}
	if verifyPIN("pin", []byte("nonce-nonce-0002"), "Zed", a) {
		t.Fatal("a mac replayed on another connection (different nonce) must fail")
	}
	if verifyPIN("pin", []byte("nonce-nonce-0001"), "Eve", a) {
		t.Fatal("a mac must not be reusable under a different name")
	}
	if verifyPIN("pin", []byte("nonce-nonce-0001"), "Zed", a[:16]) {
		t.Fatal("truncated mac accepted")
	}
}

func TestPINBruteForceBan(t *testing.T) {
	s := startServer(t, func(c *Config) {
		c.PIN = "s3cretpin"
		c.MaxFails = 3
		c.FailDelay = 5 * time.Millisecond
		c.BanFor = time.Minute
	})
	for i := 0; i < 3; i++ {
		x := dialPIN(t, s, "Eve", ProtoVersion, "guess"+strconv.Itoa(i))
		x.tcp.SetReadDeadline(time.Now().Add(2 * time.Second))
		readFrame(x.tcp)
	}
	// Now even the correct PIN is refused from this address: the connection is dropped before any handshake.
	c, err := net.Dial("tcp", "127.0.0.1:"+strconv.Itoa(s.Port()))
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	c.SetReadDeadline(time.Now().Add(time.Second))
	if _, _, err := readFrame(c); err == nil {
		t.Fatal("banned address must not even receive a challenge")
	}
}
