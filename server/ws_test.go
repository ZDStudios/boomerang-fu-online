package main

import (
	"bufio"
	"crypto/rand"
	"crypto/sha1"
	"encoding/base64"
	"encoding/binary"
	"io"
	"net"
	"net/http/httptest"
	"strings"
	"testing"
	"time"
)

// ---- minimal WebSocket test client (masked frames, as the RFC requires of clients) ----

type wsc struct {
	t     *testing.T
	c     net.Conn
	br    *bufio.Reader
	slot  int
	code  string
	host  int
	nonce []byte
}

func wsDialRaw(t *testing.T, ts *httptest.Server, key string) (net.Conn, *bufio.Reader, string) {
	addr := strings.TrimPrefix(ts.URL, "http://")
	c, err := net.Dial("tcp", addr)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { c.Close() })
	req := "GET /ws HTTP/1.1\r\nHost: " + addr + "\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: " + key + "\r\nSec-WebSocket-Version: 13\r\n\r\n"
	c.Write([]byte(req))
	br := bufio.NewReader(c)
	status, _ := br.ReadString('\n')
	hdrs := ""
	for {
		l, err := br.ReadString('\n')
		if err != nil || l == "\r\n" {
			break
		}
		hdrs += l
	}
	return c, br, status + hdrs
}

func wsDial(t *testing.T, ts *httptest.Server, name, pin string) *wsc {
	var kb [16]byte
	rand.Read(kb[:])
	key := base64.StdEncoding.EncodeToString(kb[:])
	c, br, resp := wsDialRaw(t, ts, key)
	sum := sha1.Sum([]byte(key + wsGUID))
	if !strings.Contains(resp, "101") || !strings.Contains(resp, base64.StdEncoding.EncodeToString(sum[:])) {
		t.Fatalf("bad upgrade response: %q", resp)
	}
	x := &wsc{t: t, c: c, br: br}
	typ, body := x.recv()
	if typ != sChallenge {
		t.Fatalf("expected challenge, got %d", typ)
	}
	x.nonce = body[2:18]
	var w wbuf
	w.u8(ProtoVersion)
	w.str(name)
	if pin != "" {
		mac := computeMAC(pin, x.nonce, name)
		w.u8(byte(len(mac)))
		w.b = append(w.b, mac...)
	} else {
		w.u8(0)
	}
	x.send(cHello, w.b)
	return x
}

func (x *wsc) send(typ byte, payload []byte) {
	msg := append([]byte{typ}, payload...)
	hdr := []byte{0x82}
	switch {
	case len(msg) < 126:
		hdr = append(hdr, 0x80|byte(len(msg)))
	default:
		hdr = append(hdr, 0x80|126, byte(len(msg)>>8), byte(len(msg)))
	}
	mask := []byte{1, 2, 3, 4}
	hdr = append(hdr, mask...)
	for i := range msg {
		msg[i] ^= mask[i&3]
	}
	x.c.Write(append(hdr, msg...))
}

func (x *wsc) recv() (byte, []byte) {
	x.t.Helper()
	x.c.SetReadDeadline(time.Now().Add(2 * time.Second))
	var h [2]byte
	if _, err := io.ReadFull(x.br, h[:]); err != nil {
		x.t.Fatalf("recv: %v", err)
	}
	n := int(h[1] & 0x7F)
	if n == 126 {
		var b [2]byte
		io.ReadFull(x.br, b[:])
		n = int(binary.BigEndian.Uint16(b[:]))
	}
	buf := make([]byte, n)
	io.ReadFull(x.br, buf)
	return buf[0], buf[1:]
}

func (x *wsc) expect(typ byte) []byte {
	x.t.Helper()
	for {
		got, body := x.recv()
		if got == typ {
			return body
		}
		if got == sError {
			r := rbuf{b: body}
			x.t.Fatalf("server error while waiting for %d: %s", typ, r.str())
		}
	}
}

func (x *wsc) state() {
	r := rbuf{b: x.expect(sRoomState)}
	x.code = r.str()
	x.slot = int(r.u8())
	x.host = int(r.u8())
}

func startWS(t *testing.T, mut func(*Config)) *httptest.Server {
	cfg := DefaultConfig()
	cfg.FailDelay = 5 * time.Millisecond
	if mut != nil {
		mut(&cfg)
	}
	s := NewServer(cfg)
	ts := httptest.NewServer(s.HTTPHandler())
	t.Cleanup(ts.Close)
	return ts
}

func TestWebSocketHandshakeAndRoom(t *testing.T) {
	ts := startWS(t, nil)
	a := wsDial(t, ts, "Ann", "")
	a.expect(sWelcome)
	a.send(cCreateRoom, []byte{4})
	a.state()
	if a.slot != 0 || a.host != 0 || len(a.code) != 4 {
		t.Fatalf("bad room state slot=%d host=%d code=%q", a.slot, a.host, a.code)
	}
	b := wsDial(t, ts, "Bo", "")
	b.expect(sWelcome)
	var w wbuf
	w.str(a.code)
	b.send(cJoinRoom, w.b)
	b.state()
	if b.slot != 1 {
		t.Fatalf("bo slot=%d", b.slot)
	}
}

func TestWebSocketDataFanoutAndPingEcho(t *testing.T) {
	ts := startWS(t, nil)
	a := wsDial(t, ts, "Ann", "")
	a.expect(sWelcome)
	a.send(cCreateRoom, []byte{4})
	a.state()
	b := wsDial(t, ts, "Bo", "")
	b.expect(sWelcome)
	var w wbuf
	w.str(a.code)
	b.send(cJoinRoom, w.b)
	b.state()
	a.state() // a sees b join

	a.send(cData, []byte("input-1"))
	body := b.expect(sData)
	if body[0] != 0 || string(body[1:]) != "input-1" {
		t.Fatalf("data frame wrong: slot=%d payload=%q", body[0], body[1:])
	}
	a.send(cPing, []byte{9, 8, 7, 6})
	if p := a.expect(sPong); len(p) != 4 || p[0] != 9 || p[3] != 6 {
		t.Fatalf("pong must echo the ping payload, got %v", p)
	}
}

func TestWebSocketPIN(t *testing.T) {
	ts := startWS(t, func(c *Config) { c.PIN = "tunnel-pin" })
	ok := wsDial(t, ts, "Good", "tunnel-pin")
	ok.expect(sWelcome)
	bad := wsDial(t, ts, "Bad", "nope")
	r := rbuf{b: bad.expect(sError)}
	if m := r.str(); m != "wrong server PIN" {
		t.Fatalf("message=%q", m)
	}
}

func TestQuickModeAutoJoinsEveryoneIntoOneRoom(t *testing.T) {
	ts := startWS(t, func(c *Config) { c.AutoRoom = true })
	a := wsDial(t, ts, "Host", "")
	a.expect(sWelcome)
	a.state()
	b := wsDial(t, ts, "Friend", "")
	b.expect(sWelcome)
	b.state()
	if a.code != quickRoomCode || b.code != quickRoomCode {
		t.Fatalf("both should be in room %q, got %q and %q", quickRoomCode, a.code, b.code)
	}
	if a.slot != 0 || b.slot != 1 || b.host != 0 {
		t.Fatalf("host should be slot 0: a=%d b=%d host=%d", a.slot, b.slot, b.host)
	}
	// host leaves: the friend becomes host, and a newcomer lands in the same room
	a.c.Close()
	b.state()
	if b.host != 1 {
		t.Fatalf("host should migrate to slot 1, got %d", b.host)
	}
	c := wsDial(t, ts, "Late", "")
	c.expect(sWelcome)
	c.state()
	if c.code != quickRoomCode {
		t.Fatalf("late joiner room %q", c.code)
	}
}

func TestWebSocketRejectsUnmaskedFramesAndBadUpgrade(t *testing.T) {
	ts := startWS(t, nil)
	var kb [16]byte
	rand.Read(kb[:])
	key := base64.StdEncoding.EncodeToString(kb[:])
	c, br, resp := wsDialRaw(t, ts, key)
	if !strings.Contains(resp, "101") {
		t.Fatalf("upgrade failed: %q", resp)
	}
	// read the challenge, then send an UNMASKED frame: the server must drop us
	h := make([]byte, 2)
	io.ReadFull(br, h)
	io.ReadFull(br, make([]byte, int(h[1]&0x7F)))
	c.Write([]byte{0x82, 3, cHello, 0, 0}) // mask bit not set
	c.SetReadDeadline(time.Now().Add(2 * time.Second))
	if _, err := br.ReadByte(); err == nil {
		t.Fatal("server should close the connection after an unmasked client frame")
	}

	// a plain GET (no upgrade headers) must not be treated as a websocket
	resp2 := httptestGet(t, ts.URL+"/ws")
	if resp2 == 101 {
		t.Fatal("plain request upgraded")
	}
}

func httptestGet(t *testing.T, url string) int {
	c, err := net.Dial("tcp", strings.TrimPrefix(url[:strings.LastIndex(url, "/ws")], "http://"))
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	c.Write([]byte("GET /ws HTTP/1.1\r\nHost: x\r\n\r\n"))
	line, _ := bufio.NewReader(c).ReadString('\n')
	if strings.Contains(line, "101") {
		return 101
	}
	return 0
}
