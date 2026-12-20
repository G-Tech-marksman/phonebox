package main

import (
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"time"
)

const phoneboxDefaultPort = 1766
const phoneboxDefaultPath = "/panel/"

// PhoneboxSession is a connection to a desktop Phonebox agent (Wi‑Fi pair + /panel/).
type PhoneboxSession struct {
	ID          int      `json:"id"`
	Name        string   `json:"name"`
	Scheme      string   `json:"scheme"` // http | https
	Host        string   `json:"host"`
	Hosts       []string `json:"hosts,omitempty"`
	Port        int      `json:"port"`
	Path        string   `json:"path"`
	Enabled     bool     `json:"enabled"`
	Hidden      bool     `json:"hidden"`
	Paired      bool     `json:"paired"`
	Fingerprint string   `json:"fingerprint,omitempty"`
	/** Wi‑Fi token from POST /api/pair/claim — never sent to the UI. */
	Token string `json:"token,omitempty"`
}

type PhoneboxLiveSlot struct {
	OK     bool            `json:"ok"`
	URL    string          `json:"url"`
	Error  string          `json:"error,omitempty"`
	At     string          `json:"at,omitempty"`
	Paired bool            `json:"paired,omitempty"`
	Scheme string          `json:"scheme,omitempty"`
	Host   string          `json:"host,omitempty"`
	// State is the PhoneBox agent GET /api/state payload (Bearer), when sync succeeds.
	State json.RawMessage `json:"state,omitempty"`
	// HostName / OS from state for quick UI chrome without re-parsing.
	HostName string `json:"hostName,omitempty"`
	OS       string `json:"os,omitempty"`
}

// publicPhonebox redacts the pairing token for API responses.
func publicPhonebox(s PhoneboxSession) map[string]any {
	return map[string]any{
		"id":          s.ID,
		"name":        s.Name,
		"scheme":      s.Scheme,
		"host":        s.Host,
		"hosts":       s.Hosts,
		"port":        s.Port,
		"path":        s.Path,
		"enabled":     s.Enabled,
		"hidden":      s.Hidden,
		"paired":      s.Paired || strings.TrimSpace(s.Token) != "",
		"fingerprint": s.Fingerprint,
		"hasToken":    strings.TrimSpace(s.Token) != "",
		"check": func() string {
			fp := strings.ToUpper(s.Fingerprint)
			if len(fp) < 8 {
				return fp
			}
			return fp[:4] + " " + fp[4:8]
		}(),
	}
}

func publicPhoneboxList(list []PhoneboxSession) []map[string]any {
	out := make([]map[string]any, 0, len(list))
	for _, s := range list {
		out = append(out, publicPhonebox(s))
	}
	return out
}

func (a *App) phoneboxPath() string {
	return filepath.Join(exeDir(), "phonebox-sessions.json")
}

func newPhoneboxSession(id int) PhoneboxSession {
	return PhoneboxSession{
		ID:     id,
		Name:   fmt.Sprintf("Phonebox %d", id),
		Scheme: "http",
		Host:   "127.0.0.1",
		Port:   phoneboxDefaultPort,
		Path:   phoneboxDefaultPath,
		Hidden: false,
	}
}

func normalizePhoneboxSession(s PhoneboxSession, fallbackID int) PhoneboxSession {
	if s.ID < 1 {
		s.ID = fallbackID
	}
	if strings.TrimSpace(s.Name) == "" {
		s.Name = fmt.Sprintf("Phonebox %d", s.ID)
	}
	scheme := strings.ToLower(strings.TrimSpace(s.Scheme))
	if scheme != "https" {
		scheme = "http"
	}
	s.Scheme = scheme
	if strings.TrimSpace(s.Host) == "" {
		s.Host = "127.0.0.1"
	}
	if s.Port < 1 || s.Port > 65535 {
		s.Port = phoneboxDefaultPort
	}
	path := strings.TrimSpace(s.Path)
	if path == "" {
		path = phoneboxDefaultPath
	}
	if !strings.HasPrefix(path, "/") {
		path = "/" + path
	}
	if !strings.HasSuffix(path, "/") {
		path += "/"
	}
	s.Path = path
	return s
}

func (a *App) loadPhonebox() {
	raw, err := os.ReadFile(a.phoneboxPath())
	if err != nil {
		a.phonebox = []PhoneboxSession{}
		_ = a.savePhoneboxLocked()
		return
	}
	var loaded []PhoneboxSession
	if err := json.Unmarshal(raw, &loaded); err != nil {
		a.phonebox = []PhoneboxSession{}
		_ = a.savePhoneboxLocked()
		return
	}
	if len(loaded) > maxSessions {
		loaded = loaded[:maxSessions]
	}
	next := make([]PhoneboxSession, 0, len(loaded))
	used := map[int]bool{}
	nextID := 1
	for _, s := range loaded {
		s = normalizePhoneboxSession(s, nextID)
		if s.ID < 1 || used[s.ID] {
			for used[nextID] {
				nextID++
			}
			s.ID = nextID
		}
		used[s.ID] = true
		if s.ID >= nextID {
			nextID = s.ID + 1
		}
		next = append(next, s)
	}
	a.phonebox = next
}

func (a *App) savePhoneboxLocked() error {
	raw, err := json.MarshalIndent(a.phonebox, "", "  ")
	if err != nil {
		return err
	}
	tmp := a.phoneboxPath() + ".tmp"
	if err := os.WriteFile(tmp, raw, 0o644); err != nil {
		return err
	}
	return os.Rename(tmp, a.phoneboxPath())
}

func (a *App) indexOfPhonebox(id int) int {
	for i := range a.phonebox {
		if a.phonebox[i].ID == id {
			return i
		}
	}
	return -1
}

func (a *App) nextPhoneboxIDLocked() int {
	maxID := 0
	for _, s := range a.phonebox {
		if s.ID > maxID {
			maxID = s.ID
		}
	}
	return maxID + 1
}

func (a *App) phoneboxURL(s PhoneboxSession) string {
	host := strings.TrimSpace(s.Host)
	path := s.Path
	if path == "" {
		path = phoneboxDefaultPath
	}
	scheme := s.Scheme
	if scheme != "https" {
		scheme = "http"
	}
	return fmt.Sprintf("%s://%s:%d%s", scheme, host, s.Port, path)
}

func (a *App) probePhonebox(s PhoneboxSession) PhoneboxLiveSlot {
	if strings.TrimSpace(s.Token) != "" {
		return a.probePhoneboxAuthenticated(s)
	}
	url := a.phoneboxURL(s)
	slot := PhoneboxLiveSlot{URL: url, At: time.Now().UTC().Format(time.RFC3339), Paired: false}
	if !s.Enabled {
		slot.Error = "disconnected"
		return slot
	}
	req, err := http.NewRequest(http.MethodGet, url, nil)
	if err != nil {
		slot.Error = err.Error()
		return slot
	}
	req.Header.Set("Cache-Control", "no-store")
	res, err := a.client.Do(req)
	if err != nil {
		slot.Error = err.Error()
		return slot
	}
	defer res.Body.Close()
	_, _ = io.Copy(io.Discard, io.LimitReader(res.Body, 1<<16))
	if res.StatusCode >= 400 {
		slot.Error = fmt.Sprintf("HTTP %d", res.StatusCode)
		return slot
	}
	slot.OK = true
	return slot
}

func (a *App) handlePhoneboxSessions(w http.ResponseWriter, r *http.Request) {
	switch r.Method {
	case http.MethodGet:
		a.mu.RLock()
		defer a.mu.RUnlock()
		shown := 0
		for _, s := range a.phonebox {
			if !s.Hidden {
				shown++
			}
		}
		writeJSON(w, http.StatusOK, map[string]any{
			"sessions": publicPhoneboxList(a.phonebox),
			"max":      maxSessions,
			"count":    len(a.phonebox),
			"shown":    shown,
			"hidden":   len(a.phonebox) - shown,
		})
	case http.MethodPost:
		a.handleAddPhonebox(w, r)
	case http.MethodPut:
		a.handleReorderPhonebox(w, r)
	default:
		writeJSON(w, http.StatusMethodNotAllowed, map[string]string{"error": "method not allowed"})
	}
}

func (a *App) handleReorderPhonebox(w http.ResponseWriter, r *http.Request) {
	var body struct {
		Order []int `json:"order"`
	}
	if err := json.NewDecoder(io.LimitReader(r.Body, 1<<16)).Decode(&body); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]string{"error": "invalid JSON"})
		return
	}
	if len(body.Order) == 0 {
		writeJSON(w, http.StatusBadRequest, map[string]string{"error": "order is required"})
		return
	}
	a.mu.Lock()
	defer a.mu.Unlock()
	if len(body.Order) != len(a.phonebox) {
		writeJSON(w, http.StatusBadRequest, map[string]string{"error": "order must include every session once"})
		return
	}
	byID := make(map[int]PhoneboxSession, len(a.phonebox))
	for _, s := range a.phonebox {
		byID[s.ID] = s
	}
	seen := make(map[int]bool, len(body.Order))
	next := make([]PhoneboxSession, 0, len(body.Order))
	for _, id := range body.Order {
		s, ok := byID[id]
		if !ok {
			writeJSON(w, http.StatusBadRequest, map[string]string{"error": fmt.Sprintf("unknown session id %d", id)})
			return
		}
		if seen[id] {
			writeJSON(w, http.StatusBadRequest, map[string]string{"error": "duplicate session id in order"})
			return
		}
		seen[id] = true
		next = append(next, s)
	}
	a.phonebox = next
	if err := a.savePhoneboxLocked(); err != nil {
		writeJSON(w, http.StatusInternalServerError, map[string]string{"error": err.Error()})
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"sessions": publicPhoneboxList(a.phonebox), "count": len(a.phonebox)})
}

func (a *App) handleAddPhonebox(w http.ResponseWriter, r *http.Request) {
	var body struct {
		Name   *string `json:"name"`
		Scheme *string `json:"scheme"`
		Host   *string `json:"host"`
		Port   *int    `json:"port"`
		Path   *string `json:"path"`
	}
	if r.Body != nil {
		_ = json.NewDecoder(io.LimitReader(r.Body, 1<<16)).Decode(&body)
	}
	a.mu.Lock()
	defer a.mu.Unlock()
	if len(a.phonebox) >= maxSessions {
		writeJSON(w, http.StatusBadRequest, map[string]string{
			"error": fmt.Sprintf("maximum of %d sessions reached", maxSessions),
		})
		return
	}
	s := newPhoneboxSession(a.nextPhoneboxIDLocked())
	if body.Name != nil && strings.TrimSpace(*body.Name) != "" {
		s.Name = strings.TrimSpace(*body.Name)
	}
	if body.Scheme != nil {
		s.Scheme = strings.TrimSpace(*body.Scheme)
	}
	if body.Host != nil && strings.TrimSpace(*body.Host) != "" {
		s.Host = strings.TrimSpace(*body.Host)
	}
	if body.Port != nil {
		p := *body.Port
		if p < 1 || p > 65535 {
			writeJSON(w, http.StatusBadRequest, map[string]string{"error": "port must be 1–65535"})
			return
		}
		s.Port = p
	}
	if body.Path != nil {
		s.Path = strings.TrimSpace(*body.Path)
	}
	s = normalizePhoneboxSession(s, s.ID)
	a.phonebox = append(a.phonebox, s)
	if err := a.savePhoneboxLocked(); err != nil {
		writeJSON(w, http.StatusInternalServerError, map[string]string{"error": err.Error()})
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"session": publicPhonebox(s), "sessions": publicPhoneboxList(a.phonebox)})
}

func (a *App) handlePhoneboxSession(w http.ResponseWriter, r *http.Request) {
	parts := strings.Split(strings.Trim(strings.TrimPrefix(r.URL.Path, "/api/phonebox/sessions/"), "/"), "/")
	if len(parts) == 0 || parts[0] == "" {
		writeJSON(w, http.StatusNotFound, map[string]string{"error": "not found"})
		return
	}
	id, err := strconv.Atoi(parts[0])
	if err != nil || id < 1 {
		writeJSON(w, http.StatusNotFound, map[string]string{"error": "not found"})
		return
	}
	if len(parts) == 2 {
		switch parts[1] {
		case "state", "config", "quotas":
			a.handlePhoneboxAgentProxy(w, r, id, parts[1])
			return
		default:
			a.handlePhoneboxAction(w, r, id, parts[1])
			return
		}
	}
	if len(parts) != 1 {
		writeJSON(w, http.StatusNotFound, map[string]string{"error": "not found"})
		return
	}
	switch r.Method {
	case http.MethodPut:
		a.handleUpdatePhonebox(w, r, id)
	case http.MethodDelete:
		a.handleDeletePhonebox(w, r, id)
	default:
		writeJSON(w, http.StatusMethodNotAllowed, map[string]string{"error": "method not allowed"})
	}
}

func (a *App) handleUpdatePhonebox(w http.ResponseWriter, r *http.Request, id int) {
	var body struct {
		Name   *string `json:"name"`
		Scheme *string `json:"scheme"`
		Host   *string `json:"host"`
		Port   *int    `json:"port"`
		Path   *string `json:"path"`
		Hidden *bool   `json:"hidden"`
	}
	if err := json.NewDecoder(io.LimitReader(r.Body, 1<<16)).Decode(&body); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]string{"error": "invalid JSON"})
		return
	}
	a.mu.Lock()
	defer a.mu.Unlock()
	idx := a.indexOfPhonebox(id)
	if idx < 0 {
		writeJSON(w, http.StatusNotFound, map[string]string{"error": "session not found"})
		return
	}
	if body.Name != nil {
		a.phonebox[idx].Name = strings.TrimSpace(*body.Name)
	}
	if body.Scheme != nil {
		a.phonebox[idx].Scheme = strings.TrimSpace(*body.Scheme)
	}
	if body.Host != nil {
		a.phonebox[idx].Host = strings.TrimSpace(*body.Host)
	}
	if body.Port != nil {
		p := *body.Port
		if p < 1 || p > 65535 {
			writeJSON(w, http.StatusBadRequest, map[string]string{"error": "port must be 1–65535"})
			return
		}
		a.phonebox[idx].Port = p
	}
	if body.Path != nil {
		a.phonebox[idx].Path = strings.TrimSpace(*body.Path)
	}
	if body.Hidden != nil {
		a.phonebox[idx].Hidden = *body.Hidden
		if *body.Hidden {
			delete(a.phoneLive, id)
		}
	}
	a.phonebox[idx] = normalizePhoneboxSession(a.phonebox[idx], id)
	if err := a.savePhoneboxLocked(); err != nil {
		writeJSON(w, http.StatusInternalServerError, map[string]string{"error": err.Error()})
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"session": publicPhonebox(a.phonebox[idx]), "sessions": publicPhoneboxList(a.phonebox)})
}

func (a *App) handleDeletePhonebox(w http.ResponseWriter, _ *http.Request, id int) {
	a.mu.Lock()
	defer a.mu.Unlock()
	idx := a.indexOfPhonebox(id)
	if idx < 0 {
		writeJSON(w, http.StatusNotFound, map[string]string{"error": "session not found"})
		return
	}
	a.phonebox = append(a.phonebox[:idx], a.phonebox[idx+1:]...)
	delete(a.phoneLive, id)
	if err := a.savePhoneboxLocked(); err != nil {
		writeJSON(w, http.StatusInternalServerError, map[string]string{"error": err.Error()})
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"ok": true, "sessions": publicPhoneboxList(a.phonebox)})
}

func (a *App) handlePhoneboxAction(w http.ResponseWriter, r *http.Request, id int, action string) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]string{"error": "method not allowed"})
		return
	}
	a.mu.Lock()
	defer a.mu.Unlock()
	idx := a.indexOfPhonebox(id)
	if idx < 0 {
		writeJSON(w, http.StatusNotFound, map[string]string{"error": "session not found"})
		return
	}
	switch action {
	case "connect":
		host := strings.TrimSpace(a.phonebox[idx].Host)
		if host == "" {
			writeJSON(w, http.StatusBadRequest, map[string]string{"error": "host is required"})
			return
		}
		if strings.TrimSpace(a.phonebox[idx].Token) == "" {
			writeJSON(w, http.StatusBadRequest, map[string]string{
				"error": "not paired — paste a phonebox://pair link and Save & Connect to claim the one-time code",
			})
			return
		}
		a.phonebox[idx].Hidden = false
		a.phonebox[idx].Enabled = true
		a.phonebox[idx].Paired = true
	case "disconnect":
		a.phonebox[idx].Enabled = false
		delete(a.phoneLive, id)
	case "hide":
		a.phonebox[idx].Hidden = true
		delete(a.phoneLive, id)
	case "show":
		a.phonebox[idx].Hidden = false
	default:
		writeJSON(w, http.StatusNotFound, map[string]string{"error": "unknown action"})
		return
	}
	if err := a.savePhoneboxLocked(); err != nil {
		writeJSON(w, http.StatusInternalServerError, map[string]string{"error": err.Error()})
		return
	}
	if action == "connect" {
		s := a.phonebox[idx]
		a.mu.Unlock()
		slot := a.probePhonebox(s)
		a.mu.Lock()
		a.phoneLive[id] = slot
	}
	writeJSON(w, http.StatusOK, map[string]any{"session": publicPhonebox(a.phonebox[idx]), "sessions": publicPhoneboxList(a.phonebox)})
}

func (a *App) handlePhoneboxLive(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodGet {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]string{"error": "method not allowed"})
		return
	}
	a.mu.RLock()
	snapshot := append([]PhoneboxSession(nil), a.phonebox...)
	a.mu.RUnlock()

	next := make(map[int]PhoneboxLiveSlot, len(snapshot))
	for _, s := range snapshot {
		if s.Hidden {
			continue
		}
		if !s.Enabled {
			next[s.ID] = PhoneboxLiveSlot{URL: a.phoneboxURL(s), Error: "disconnected"}
			continue
		}
		next[s.ID] = a.probePhonebox(s)
	}
	a.mu.Lock()
	a.phoneLive = next
	a.mu.Unlock()
	writeJSON(w, http.StatusOK, map[string]any{"live": next})
}

func (a *App) handleMode(w http.ResponseWriter, r *http.Request) {
	switch r.Method {
	case http.MethodGet:
		s := a.loadUpdateSettings()
		mode := strings.TrimSpace(s.LastMode)
		if mode != "gauges" {
			mode = "phonebox"
		}
		writeJSON(w, http.StatusOK, map[string]string{"mode": mode})
	case http.MethodPut:
		var body struct {
			Mode string `json:"mode"`
		}
		if err := json.NewDecoder(io.LimitReader(r.Body, 1<<12)).Decode(&body); err != nil {
			writeJSON(w, http.StatusBadRequest, map[string]string{"error": "invalid JSON"})
			return
		}
		mode := strings.TrimSpace(body.Mode)
		if mode != "gauges" {
			mode = "phonebox"
		}
		s := a.loadUpdateSettings()
		s.LastMode = mode
		if err := a.saveUpdateSettings(s); err != nil {
			writeJSON(w, http.StatusInternalServerError, map[string]string{"error": err.Error()})
			return
		}
		writeJSON(w, http.StatusOK, map[string]string{"mode": mode})
	default:
		writeJSON(w, http.StatusMethodNotAllowed, map[string]string{"error": "method not allowed"})
	}
}
