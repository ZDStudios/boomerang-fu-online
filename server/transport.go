package main

import (
	"errors"
	"net"
	"time"
)

// transport is how one client's reliable message stream reaches the server: raw TCP (length-prefixed frames)
// or a WebSocket (one frame per binary message). Frames are always handed around in TCP form
// (u16 length | u8 type | payload); the WebSocket transport simply drops the length prefix on the wire.
type transport interface {
	readFrame() (typ byte, body []byte, err error)
	writeFrame(frame []byte) error
	setReadDeadline(t time.Time) error
	close() error
	isWS() bool
}

type tcpTransport struct{ c net.Conn }

func (t *tcpTransport) readFrame() (byte, []byte, error)  { return readFrame(t.c) }
func (t *tcpTransport) writeFrame(f []byte) error         { _, err := t.c.Write(f); return err }
func (t *tcpTransport) setReadDeadline(d time.Time) error { return t.c.SetReadDeadline(d) }
func (t *tcpTransport) close() error                      { return t.c.Close() }
func (t *tcpTransport) isWS() bool                        { return false }

type wsTransport struct{ w *wsConn }

func (t *wsTransport) readFrame() (byte, []byte, error) {
	msg, err := t.w.readMessage()
	if err != nil {
		return 0, nil, err
	}
	if len(msg) < 1 {
		return 0, nil, errors.New("empty message")
	}
	return msg[0], msg[1:], nil
}
func (t *wsTransport) writeFrame(f []byte) error {
	if len(f) < 3 {
		return errors.New("short frame")
	}
	return t.w.writeBinary(f[2:])
}
func (t *wsTransport) setReadDeadline(d time.Time) error { return t.w.c.SetReadDeadline(d) }
func (t *wsTransport) close() error                      { return t.w.Close() }
func (t *wsTransport) isWS() bool                        { return true }
