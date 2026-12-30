package main

import "testing"

func TestClosePinHashRoundTrip(t *testing.T) {
	salt, err := newClosePinSalt()
	if err != nil {
		t.Fatal(err)
	}
	h := hashClosePin(salt, "1234")
	if h == "" {
		t.Fatal("empty hash")
	}
	if hashClosePin(salt, "1234") != h {
		t.Fatal("not stable")
	}
	if hashClosePin(salt, "1235") == h {
		t.Fatal("collision")
	}
	s := UpdateSettings{ClosePinEnabled: true, ClosePinSalt: salt, ClosePinHash: h}
	if !s.closePinEnabled() {
		t.Fatal("expected enabled")
	}
	pin, msg := normalizeClosePin("12")
	if pin != "" || msg == "" {
		t.Fatal("expected short pin reject")
	}
	pin, msg = normalizeClosePin("12ab")
	if pin != "" || msg == "" {
		t.Fatal("expected non-digit reject")
	}
	pin, msg = normalizeClosePin("4321")
	if pin != "4321" || msg != "" {
		t.Fatalf("got %q %q", pin, msg)
	}
}
