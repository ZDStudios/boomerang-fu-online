package main

// Wire protocol for the Boomerang Fu relay.
//
// TCP (reliable, ordered) carries lobby/room control and match events.
//   frame  = u16 length (type + payload, little endian) | u8 type | payload
//   string = u8 length | utf8 bytes
//
// UDP (unreliable, unordered) carries realtime input + position traffic.
//   client -> server : u64 token | u8 kind | payload
//   server -> client : u8 kind | payload
//
// The relay never parses game payloads. It only fans them out to the other
// members of the sender's room, prefixed with the sender's slot number.

import "encoding/binary"

const (
	ProtoVersion = 3

	// Client -> server (TCP)
	cHello      = 1 // u8 version | str name | u8 macLen | mac   (mac = HMAC-SHA256(key=PIN, nonce || name), empty if no PIN needed)
	cCreateRoom = 2 // u8 maxPlayers | (optional) u8 public | str lobbyName
	cJoinRoom   = 3 // str code
	cLeaveRoom  = 4 //
	cRelay      = 5 // u8 target (0xFF = everyone else) | payload
	cPing       = 6 // (optional payload, echoed back in sPong so a client can measure round-trip time)
	cSetStatus  = 7 // u8 flags (bit0 = match in progress). Host only.
	cListRooms  = 8 // -> sRoomList (public rooms only)
	cData       = 9 // payload. WebSocket clients' stand-in for a UDP packet: fanned out to the room like UDP data

	// Server -> client (TCP)
	sWelcome   = 101 // u32 clientId | u64 udpToken
	sRoomState = 102 // str code | u8 yourSlot | u8 hostSlot | u8 max | u8 flags | str lobbyName | u8 count | count x (u8 slot | str name)
	//                   flags: bit0 public, bit1 match in progress
	sRelayFrom = 103 // u8 fromSlot | payload
	sError     = 104 // str message
	sRoomLeft  = 105 // str reason
	sPong      = 106 //
	sData      = 109 // u8 fromSlot | payload   (WebSocket clients' stand-in for UDP data)
	sChallenge = 108 // u8 version | u8 pinRequired | 16 byte nonce   (sent first, unprompted, right after connect)
	sRoomList  = 107 // u8 count | count x (str code | str lobbyName | u8 players | u8 max | u8 flags)

	// UDP kinds
	uBind = 1 // client -> server: register this source address. server -> client: ack
	uData = 2 // client -> server: payload. server -> client: u8 fromSlot | payload
	uPing = 3 // echoed back verbatim (first 16 payload bytes)

	targetAll = 0xFF

	maxSlots       = 8
	maxFrame       = 16 * 1024
	maxUDPPacket   = 1200
	maxNameLen     = 24
	roomCodeLen    = 4
	roomCodeAlphab = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"
)

type wbuf struct{ b []byte }

func (w *wbuf) u8(v byte)    { w.b = append(w.b, v) }
func (w *wbuf) u32(v uint32) { w.b = binary.LittleEndian.AppendUint32(w.b, v) }
func (w *wbuf) u64(v uint64) { w.b = binary.LittleEndian.AppendUint64(w.b, v) }
func (w *wbuf) str(s string) {
	if len(s) > 255 {
		s = s[:255]
	}
	w.u8(byte(len(s)))
	w.b = append(w.b, s...)
}

// frame wraps a message type and payload for TCP.
func frame(typ byte, payload []byte) []byte {
	n := 1 + len(payload)
	out := make([]byte, 0, 2+n)
	out = binary.LittleEndian.AppendUint16(out, uint16(n))
	out = append(out, typ)
	out = append(out, payload...)
	return out
}

type rbuf struct {
	b   []byte
	bad bool
}

func (r *rbuf) u8() byte {
	if len(r.b) < 1 {
		r.bad = true
		return 0
	}
	v := r.b[0]
	r.b = r.b[1:]
	return v
}

func (r *rbuf) str() string {
	n := int(r.u8())
	if len(r.b) < n {
		r.bad = true
		return ""
	}
	s := string(r.b[:n])
	r.b = r.b[n:]
	return s
}

func (r *rbuf) rest() []byte { return r.b }

func (r *rbuf) Remaining() int { return len(r.b) }
