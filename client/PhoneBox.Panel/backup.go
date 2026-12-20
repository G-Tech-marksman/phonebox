package main

import (
	"encoding/json"
	"io"
	"net/http"
	"os"
	"time"
)

// PanelBackup is a local export of gauges + phonebox sessions (tokens included).
type PanelBackup struct {
	Version    string            `json:"version"`
	ExportedAt string            `json:"exportedAt"`
	Sessions   []Session         `json:"sessions"`
	Phonebox   []PhoneboxSession `json:"phonebox"`
	Mode       string            `json:"mode,omitempty"`
}

func (a *App) handleBackup(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodGet {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]string{"error": "method not allowed"})
		return
	}
	a.mu.RLock()
	sessions := append([]Session{}, a.sessions...)
	phonebox := append([]PhoneboxSession{}, a.phonebox...)
	a.mu.RUnlock()
	mode := "phonebox"
	if s := a.loadUpdateSettings(); s.LastMode == "gauges" {
		mode = "gauges"
	}
	writeJSON(w, http.StatusOK, PanelBackup{
		Version:    appVersion(),
		ExportedAt: time.Now().UTC().Format(time.RFC3339),
		Sessions:   sessions,
		Phonebox:   phonebox,
		Mode:       mode,
	})
}

func (a *App) handleRestore(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]string{"error": "method not allowed"})
		return
	}
	var body PanelBackup
	if err := json.NewDecoder(io.LimitReader(r.Body, 8<<20)).Decode(&body); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]string{"error": "invalid JSON"})
		return
	}
	if body.Sessions == nil {
		body.Sessions = []Session{}
	}
	if body.Phonebox == nil {
		body.Phonebox = []PhoneboxSession{}
	}
	for i := range body.Sessions {
		body.Sessions[i] = normalizeSession(body.Sessions[i], i+1)
	}
	for i := range body.Phonebox {
		body.Phonebox[i] = normalizePhoneboxSession(body.Phonebox[i], i+1)
	}
	a.mu.Lock()
	a.sessions = body.Sessions
	a.phonebox = body.Phonebox
	a.live = map[int]LiveSlot{}
	a.phoneLive = map[int]PhoneboxLiveSlot{}
	errSave := a.saveLocked()
	errPB := a.savePhoneboxLocked()
	a.mu.Unlock()
	if errSave != nil {
		writeJSON(w, http.StatusInternalServerError, map[string]string{"error": errSave.Error()})
		return
	}
	if errPB != nil {
		writeJSON(w, http.StatusInternalServerError, map[string]string{"error": errPB.Error()})
		return
	}
	if mode := stringsTrimMode(body.Mode); mode != "" {
		s := a.loadUpdateSettings()
		s.LastMode = mode
		_ = a.saveUpdateSettings(s)
	}
	writeJSON(w, http.StatusOK, map[string]any{
		"ok":               true,
		"sessions":         len(body.Sessions),
		"phoneboxSessions": len(body.Phonebox),
	})
}

func stringsTrimMode(raw string) string {
	switch raw {
	case "gauges", "phonebox":
		return raw
	default:
		return ""
	}
}

func (a *App) clearSessionFiles() {
	_ = os.Remove(a.dataPath)
	_ = os.Remove(a.phoneboxPath())
	a.mu.Lock()
	a.sessions = defaultSessions()
	a.phonebox = nil
	a.live = map[int]LiveSlot{}
	a.phoneLive = map[int]PhoneboxLiveSlot{}
	a.mu.Unlock()
}
