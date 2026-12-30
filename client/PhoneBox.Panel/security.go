package main

import (
	"crypto/rand"
	"crypto/sha256"
	"crypto/subtle"
	"encoding/hex"
	"encoding/json"
	"io"
	"net/http"
	"strings"
	"sync/atomic"
)

// Close-PIN settings live in panel-settings.json (same file as update settings).

func (s UpdateSettings) closePinEnabled() bool {
	return s.ClosePinEnabled && strings.TrimSpace(s.ClosePinHash) != "" && strings.TrimSpace(s.ClosePinSalt) != ""
}

func hashClosePin(saltHex, pin string) string {
	salt, err := hex.DecodeString(strings.TrimSpace(saltHex))
	if err != nil || len(salt) == 0 {
		return ""
	}
	sum := sha256.Sum256(append(append([]byte{}, salt...), []byte(pin)...))
	return hex.EncodeToString(sum[:])
}

func newClosePinSalt() (string, error) {
	b := make([]byte, 16)
	if _, err := rand.Read(b); err != nil {
		return "", err
	}
	return hex.EncodeToString(b), nil
}

func normalizeClosePin(raw string) (string, string) {
	pin := strings.TrimSpace(raw)
	if pin == "" {
		return "", "PIN is required"
	}
	if len(pin) < 4 || len(pin) > 12 {
		return "", "PIN must be 4–12 characters"
	}
	for _, r := range pin {
		if r < '0' || r > '9' {
			return "", "PIN must be digits only"
		}
	}
	return pin, ""
}

func (a *App) verifyClosePin(pin string) bool {
	s := a.loadUpdateSettings()
	if !s.closePinEnabled() {
		return true
	}
	want := strings.TrimSpace(s.ClosePinHash)
	got := hashClosePin(s.ClosePinSalt, pin)
	if want == "" || got == "" {
		return false
	}
	return subtle.ConstantTimeCompare([]byte(want), []byte(got)) == 1
}

// panelCloseLocked is mirrored for the native window (title-bar X / Alt+F4).
var panelCloseLocked atomic.Bool

func (a *App) refreshCloseLockFromSettings() {
	locked := a.loadUpdateSettings().closePinEnabled()
	panelCloseLocked.Store(locked)
	applyNativeCloseLock(locked)
}

type securityPublic struct {
	Enabled bool `json:"enabled"`
	PinSet  bool `json:"pinSet"`
}

func (a *App) handleSecurity(w http.ResponseWriter, r *http.Request) {
	switch r.Method {
	case http.MethodGet:
		s := a.loadUpdateSettings()
		writeJSON(w, http.StatusOK, securityPublic{
			Enabled: s.ClosePinEnabled && s.closePinEnabled(),
			PinSet:  strings.TrimSpace(s.ClosePinHash) != "",
		})
	case http.MethodPut:
		var body struct {
			Enabled     *bool   `json:"enabled"`
			Pin         *string `json:"pin"`
			CurrentPin  *string `json:"currentPin"`
			ClearPin    bool    `json:"clearPin"`
		}
		if err := json.NewDecoder(io.LimitReader(r.Body, 1<<16)).Decode(&body); err != nil {
			writeJSON(w, http.StatusBadRequest, map[string]string{"error": "invalid JSON"})
			return
		}
		cur := a.loadUpdateSettings()
		hadPin := cur.closePinEnabled()

		// Changing or clearing an existing PIN requires the current PIN.
		needsAuth := hadPin && (body.ClearPin || body.Pin != nil || (body.Enabled != nil && !*body.Enabled))
		if needsAuth {
			curPin := ""
			if body.CurrentPin != nil {
				curPin = *body.CurrentPin
			}
			if !a.verifyClosePin(curPin) {
				writeJSON(w, http.StatusForbidden, map[string]string{"error": "current PIN is incorrect"})
				return
			}
		}

		if body.ClearPin {
			cur.ClosePinHash = ""
			cur.ClosePinSalt = ""
			cur.ClosePinEnabled = false
		}
		if body.Pin != nil && strings.TrimSpace(*body.Pin) != "" {
			pin, errMsg := normalizeClosePin(*body.Pin)
			if errMsg != "" {
				writeJSON(w, http.StatusBadRequest, map[string]string{"error": errMsg})
				return
			}
			salt, err := newClosePinSalt()
			if err != nil {
				writeJSON(w, http.StatusInternalServerError, map[string]string{"error": "could not create PIN salt"})
				return
			}
			cur.ClosePinSalt = salt
			cur.ClosePinHash = hashClosePin(salt, pin)
		}
		if body.Enabled != nil {
			if *body.Enabled && strings.TrimSpace(cur.ClosePinHash) == "" {
				writeJSON(w, http.StatusBadRequest, map[string]string{"error": "set a PIN before enabling lock"})
				return
			}
			cur.ClosePinEnabled = *body.Enabled
		}
		if err := a.saveUpdateSettings(cur); err != nil {
			writeJSON(w, http.StatusInternalServerError, map[string]string{"error": err.Error()})
			return
		}
		a.refreshCloseLockFromSettings()
		writeJSON(w, http.StatusOK, securityPublic{
			Enabled: cur.closePinEnabled(),
			PinSet:  strings.TrimSpace(cur.ClosePinHash) != "",
		})
	default:
		writeJSON(w, http.StatusMethodNotAllowed, map[string]string{"error": "method not allowed"})
	}
}
