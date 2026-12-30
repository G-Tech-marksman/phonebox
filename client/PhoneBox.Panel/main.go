package main

import (
	"context"
	"embed"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"io/fs"
	"net"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strconv"
	"strings"
	"sync"
	"time"
)

//go:embed ui/*
var uiFS embed.FS

//go:embed phonebox-www
var phoneboxWwwFS embed.FS

//go:embed VERSION
var versionFile string

//go:embed COUNTER
var counterFile string

const defaultSessionCount = 1
const maxSessions = 50
const pollEvery = 2 * time.Second
const httpTimeout = 2500 * time.Millisecond

// appCounter is the monotonic Panel build counter used for update checks.
func appCounter() int {
	n, err := strconv.Atoi(strings.TrimSpace(counterFile))
	if err != nil || n < 1 {
		return 0
	}
	return n
}

// appVersion is a human label (marketing / release tag). Update compare uses appCounter().
func appVersion() string {
	v := strings.TrimSpace(versionFile)
	if v == "" {
		if c := appCounter(); c > 0 {
			return strconv.Itoa(c)
		}
		return "0.0.0"
	}
	return v
}

type Session struct {
	ID      int    `json:"id"`
	Name    string `json:"name"`
	Host    string `json:"host"`
	Port    int    `json:"port"`
	Path    string `json:"path"`
	Enabled bool   `json:"enabled"`
	/** Optional monitor / desk access key (Bearer + X-SM-Monitor-Token). */
	AccessKey string `json:"accessKey,omitempty"`
	/** Hidden sessions stay registered but are not shown on the main screen. */
	Hidden bool `json:"hidden"`
}

type Nic struct {
	Name string   `json:"name"`
	Up   bool     `json:"up"`
	IPv4 []string `json:"ipv4"`
	IPv6 []string `json:"ipv6"`
}

type Metrics struct {
	CPUPercent          *float64 `json:"cpu_percent"`
	CPUCores            *int     `json:"cpu_cores"`
	MemoryPercent       *float64 `json:"memory_percent"`
	StoragePercent      *float64 `json:"storage_percent"`
	NetworkGaugePercent *float64 `json:"network_gauge_percent"`
	NetworkMbps         *float64 `json:"network_mbps"`
	MemoryUsedBytes     *float64 `json:"memory_used_bytes"`
	MemoryTotalBytes    *float64 `json:"memory_total_bytes"`
	StorageUsedBytes    *float64 `json:"storage_used_bytes"`
	StorageTotalBytes   *float64 `json:"storage_total_bytes"`
	Nics                []Nic    `json:"nics"`
	NicsUp              *int     `json:"nics_up"`
	NicsTotal           *int     `json:"nics_total"`
	DatabasePercent     *float64 `json:"database_percent"`
	DatabaseOK          *bool    `json:"database_ok"`
	DatabaseLatencyMs   *float64 `json:"database_latency_ms"`
	DatabaseSizeBytes   *float64 `json:"database_size_bytes"`
	DatabaseWalBytes    *float64 `json:"database_wal_bytes"`
	Hostname            string   `json:"hostname"`
	SampledAt           string   `json:"sampled_at"`
}

type LiveSlot struct {
	OK      bool     `json:"ok"`
	URL     string   `json:"url"`
	Error   string   `json:"error,omitempty"`
	Metrics *Metrics `json:"metrics,omitempty"`
	At      string   `json:"at,omitempty"`
}

// UpdateProgress is shared so the UI can poll percent while POST /api/update/download runs.
type UpdateProgress struct {
	Active   bool    `json:"active"`
	Stage    string  `json:"stage"` // idle | resolving | downloading | installing | done | error
	Percent  float64 `json:"percent"`
	Bytes    int64   `json:"bytes"`
	Total    int64   `json:"total"`
	Version  string  `json:"version,omitempty"`
	Message  string  `json:"message,omitempty"`
	Error    string  `json:"error,omitempty"`
	UpdatedAt string `json:"updatedAt,omitempty"`
}

type App struct {
	mu        sync.RWMutex
	sessions  []Session
	live      map[int]LiveSlot
	phonebox  []PhoneboxSession
	phoneLive map[int]PhoneboxLiveSlot
	dataPath  string
	client    *http.Client

	progressMu sync.Mutex
	progress   UpdateProgress
}

func exeDir() string {
	exe, err := os.Executable()
	if err != nil {
		cwd, _ := os.Getwd()
		return cwd
	}
	return filepath.Dir(exe)
}

func newSession(id int) Session {
	return Session{
		ID:     id,
		Name:   fmt.Sprintf("Session %d", id),
		Host:   "127.0.0.1",
		Port:   8080,
		Path:   "/api/host-metrics",
		Hidden: false,
	}
}

func defaultSessions() []Session {
	out := make([]Session, defaultSessionCount)
	for i := 0; i < defaultSessionCount; i++ {
		out[i] = newSession(i + 1)
	}
	return out
}

func normalizeSession(s Session, fallbackID int) Session {
	if s.ID < 1 {
		s.ID = fallbackID
	}
	if strings.TrimSpace(s.Name) == "" {
		s.Name = fmt.Sprintf("Session %d", s.ID)
	}
	if strings.TrimSpace(s.Host) == "" {
		s.Host = "127.0.0.1"
	}
	if s.Port < 1 || s.Port > 65535 {
		s.Port = 8080
	}
	if strings.TrimSpace(s.Path) == "" {
		s.Path = "/api/host-metrics"
	}
	if !strings.HasPrefix(s.Path, "/") {
		s.Path = "/" + s.Path
	}
	return s
}

func (a *App) load() {
	raw, err := os.ReadFile(a.dataPath)
	if err != nil {
		a.sessions = defaultSessions()
		_ = a.saveLocked()
		return
	}
	var rawItems []json.RawMessage
	if err := json.Unmarshal(raw, &rawItems); err != nil || len(rawItems) == 0 {
		// Older format was a bare Session array; try that path once more.
		var loaded []Session
		if err2 := json.Unmarshal(raw, &loaded); err2 != nil || len(loaded) == 0 {
			a.sessions = defaultSessions()
			_ = a.saveLocked()
			return
		}
		rawItems = nil
		for _, s := range loaded {
			b, _ := json.Marshal(s)
			rawItems = append(rawItems, b)
		}
	}
	if len(rawItems) > maxSessions {
		rawItems = rawItems[:maxSessions]
	}
	next := make([]Session, 0, len(rawItems))
	used := map[int]bool{}
	nextID := 1
	for _, item := range rawItems {
		var s Session
		_ = json.Unmarshal(item, &s)
		// Default missing "hidden" to false (shown) for older sessions.json files.
		var probe map[string]json.RawMessage
		_ = json.Unmarshal(item, &probe)
		if _, ok := probe["hidden"]; !ok {
			s.Hidden = false
		}
		s = normalizeSession(s, nextID)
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
	if len(next) == 0 {
		next = defaultSessions()
	}
	a.sessions = next
}

func (a *App) indexOfSession(id int) int {
	for i := range a.sessions {
		if a.sessions[i].ID == id {
			return i
		}
	}
	return -1
}

func (a *App) nextSessionIDLocked() int {
	maxID := 0
	for _, s := range a.sessions {
		if s.ID > maxID {
			maxID = s.ID
		}
	}
	return maxID + 1
}

func (a *App) saveLocked() error {
	raw, err := json.MarshalIndent(a.sessions, "", "  ")
	if err != nil {
		return err
	}
	tmp := a.dataPath + ".tmp"
	if err := os.WriteFile(tmp, raw, 0o644); err != nil {
		return err
	}
	return os.Rename(tmp, a.dataPath)
}

func (a *App) sessionURL(s Session) string {
	host := strings.TrimSpace(s.Host)
	path := s.Path
	if path == "" {
		path = "/api/host-metrics"
	}
	return fmt.Sprintf("http://%s:%d%s", host, s.Port, path)
}

func (a *App) pollOne(s Session) LiveSlot {
	url := a.sessionURL(s)
	slot := LiveSlot{URL: url, At: time.Now().UTC().Format(time.RFC3339)}
	if !s.Enabled {
		slot.Error = "disconnected"
		return slot
	}
	ctx, cancel := context.WithTimeout(context.Background(), httpTimeout)
	defer cancel()
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, url, nil)
	if err != nil {
		slot.Error = err.Error()
		return slot
	}
	req.Header.Set("Accept", "application/json")
	req.Header.Set("Cache-Control", "no-store")
	if key := strings.TrimSpace(s.AccessKey); key != "" {
		req.Header.Set("Authorization", "Bearer "+key)
		req.Header.Set("X-SM-Monitor-Token", key)
	}
	res, err := a.client.Do(req)
	if err != nil {
		slot.Error = err.Error()
		return slot
	}
	defer res.Body.Close()
	body, err := io.ReadAll(io.LimitReader(res.Body, 1<<20))
	if err != nil {
		slot.Error = err.Error()
		return slot
	}
	var payload struct {
		Metrics json.RawMessage `json:"metrics"`
		Error   string          `json:"error"`
	}
	if err := json.Unmarshal(body, &payload); err != nil {
		slot.Error = "invalid JSON from host-metrics"
		return slot
	}
	if res.StatusCode >= 400 {
		if payload.Error != "" {
			slot.Error = payload.Error
		} else {
			slot.Error = fmt.Sprintf("HTTP %d", res.StatusCode)
		}
		return slot
	}
	if len(payload.Metrics) == 0 || string(payload.Metrics) == "null" {
		slot.Error = "no metrics payload"
		return slot
	}
	var metrics Metrics
	if err := json.Unmarshal(payload.Metrics, &metrics); err != nil {
		slot.Error = "invalid metrics JSON"
		return slot
	}
	// Fill cpu_cores from loose fields if typed decode missed it.
	if metrics.CPUCores == nil {
		var loose map[string]any
		if err := json.Unmarshal(payload.Metrics, &loose); err == nil {
			if n := numberFromLoose(loose, "cpu_cores"); n != nil {
				metrics.CPUCores = n
			} else if n := numberFromLoose(loose, "cores"); n != nil {
				metrics.CPUCores = n
			} else if details, ok := loose["details"].(map[string]any); ok {
				if cpu, ok := details["cpu"].(map[string]any); ok {
					if n := numberFromLoose(cpu, "cores"); n != nil {
						metrics.CPUCores = n
					}
				}
			}
		}
	}
	slot.OK = true
	slot.Metrics = &metrics
	return slot
}

func numberFromLoose(m map[string]any, key string) *int {
	v, ok := m[key]
	if !ok || v == nil {
		return nil
	}
	switch n := v.(type) {
	case float64:
		i := int(n)
		return &i
	case json.Number:
		f, err := n.Float64()
		if err != nil {
			return nil
		}
		i := int(f)
		return &i
	case string:
		f, err := strconv.ParseFloat(strings.TrimSpace(n), 64)
		if err != nil {
			return nil
		}
		i := int(f)
		return &i
	default:
		return nil
	}
}

func (a *App) pollLoop(ctx context.Context) {
	ticker := time.NewTicker(pollEvery)
	defer ticker.Stop()
	for {
		a.mu.RLock()
		snapshot := append([]Session(nil), a.sessions...)
		a.mu.RUnlock()

		next := make(map[int]LiveSlot, len(snapshot))
		var wg sync.WaitGroup
		var mu sync.Mutex
		for _, s := range snapshot {
			if s.Hidden {
				continue
			}
			if !s.Enabled {
				mu.Lock()
				next[s.ID] = LiveSlot{URL: a.sessionURL(s), Error: "disconnected"}
				mu.Unlock()
				continue
			}
			wg.Add(1)
			go func(s Session) {
				defer wg.Done()
				slot := a.pollOne(s)
				mu.Lock()
				next[s.ID] = slot
				mu.Unlock()
			}(s)
		}
		wg.Wait()

		a.mu.Lock()
		a.live = next
		a.mu.Unlock()

		select {
		case <-ctx.Done():
			return
		case <-ticker.C:
		}
	}
}

func writeJSON(w http.ResponseWriter, status int, v any) {
	w.Header().Set("Content-Type", "application/json")
	w.Header().Set("Cache-Control", "no-store")
	w.WriteHeader(status)
	_ = json.NewEncoder(w).Encode(v)
}

func (a *App) handleSessions(w http.ResponseWriter, r *http.Request) {
	switch r.Method {
	case http.MethodGet:
		a.mu.RLock()
		defer a.mu.RUnlock()
			shown := 0
		for _, s := range a.sessions {
			if !s.Hidden {
				shown++
			}
		}
		writeJSON(w, http.StatusOK, map[string]any{
			"sessions": a.sessions,
			"max":      maxSessions,
			"count":    len(a.sessions),
			"shown":    shown,
			"hidden":   len(a.sessions) - shown,
		})
	case http.MethodPost:
		a.handleAddSession(w, r)
	case http.MethodPut:
		a.handleReorderSessions(w, r)
	default:
		writeJSON(w, http.StatusMethodNotAllowed, map[string]string{"error": "method not allowed"})
	}
}

/** PUT /api/sessions — body `{ "order": [id, id, ...] }` reorders sessions. */
func (a *App) handleReorderSessions(w http.ResponseWriter, r *http.Request) {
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
	if len(body.Order) != len(a.sessions) {
		writeJSON(w, http.StatusBadRequest, map[string]string{"error": "order must include every session once"})
		return
	}
	byID := make(map[int]Session, len(a.sessions))
	for _, s := range a.sessions {
		byID[s.ID] = s
	}
	seen := make(map[int]bool, len(body.Order))
	next := make([]Session, 0, len(body.Order))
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
	a.sessions = next
	if err := a.saveLocked(); err != nil {
		writeJSON(w, http.StatusInternalServerError, map[string]string{"error": err.Error()})
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"sessions": a.sessions, "count": len(a.sessions)})
}

func (a *App) handleAddSession(w http.ResponseWriter, r *http.Request) {
	var body struct {
		Name      *string `json:"name"`
		Host      *string `json:"host"`
		Port      *int    `json:"port"`
		Path      *string `json:"path"`
		AccessKey *string `json:"accessKey"`
	}
	if r.Body != nil {
		_ = json.NewDecoder(io.LimitReader(r.Body, 1<<16)).Decode(&body)
	}
	a.mu.Lock()
	defer a.mu.Unlock()
	if len(a.sessions) >= maxSessions {
		writeJSON(w, http.StatusBadRequest, map[string]string{
			"error": fmt.Sprintf("maximum of %d sessions reached", maxSessions),
		})
		return
	}
	s := newSession(a.nextSessionIDLocked())
	if body.Name != nil && strings.TrimSpace(*body.Name) != "" {
		s.Name = strings.TrimSpace(*body.Name)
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
		p := strings.TrimSpace(*body.Path)
		if p == "" {
			p = "/api/host-metrics"
		}
		if !strings.HasPrefix(p, "/") {
			p = "/" + p
		}
		s.Path = p
	}
	if body.AccessKey != nil {
		s.AccessKey = strings.TrimSpace(*body.AccessKey)
	}
	a.sessions = append(a.sessions, s)
	if err := a.saveLocked(); err != nil {
		writeJSON(w, http.StatusInternalServerError, map[string]string{"error": err.Error()})
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"session": s, "sessions": a.sessions})
}

func (a *App) handleSession(w http.ResponseWriter, r *http.Request) {
	parts := strings.Split(strings.Trim(strings.TrimPrefix(r.URL.Path, "/api/sessions/"), "/"), "/")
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
		a.handleSessionAction(w, r, id, parts[1])
		return
	}
	if len(parts) != 1 {
		writeJSON(w, http.StatusNotFound, map[string]string{"error": "not found"})
		return
	}

	switch r.Method {
	case http.MethodPut:
		a.handleUpdateSession(w, r, id)
	case http.MethodDelete:
		a.handleDeleteSession(w, r, id)
	default:
		writeJSON(w, http.StatusMethodNotAllowed, map[string]string{"error": "method not allowed"})
	}
}

func (a *App) handleUpdateSession(w http.ResponseWriter, r *http.Request, id int) {
	var body struct {
		Name      *string `json:"name"`
		Host      *string `json:"host"`
		Port      *int    `json:"port"`
		Path      *string `json:"path"`
		AccessKey *string `json:"accessKey"`
		Hidden    *bool   `json:"hidden"`
	}
	if err := json.NewDecoder(io.LimitReader(r.Body, 1<<16)).Decode(&body); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]string{"error": "invalid JSON"})
		return
	}
	a.mu.Lock()
	defer a.mu.Unlock()
	idx := a.indexOfSession(id)
	if idx < 0 {
		writeJSON(w, http.StatusNotFound, map[string]string{"error": "session not found"})
		return
	}
	if body.Name != nil {
		a.sessions[idx].Name = strings.TrimSpace(*body.Name)
	}
	if body.Host != nil {
		a.sessions[idx].Host = strings.TrimSpace(*body.Host)
	}
	if body.Port != nil {
		p := *body.Port
		if p < 1 || p > 65535 {
			writeJSON(w, http.StatusBadRequest, map[string]string{"error": "port must be 1–65535"})
			return
		}
		a.sessions[idx].Port = p
	}
	if body.Path != nil {
		p := strings.TrimSpace(*body.Path)
		if p == "" {
			p = "/api/host-metrics"
		}
		if !strings.HasPrefix(p, "/") {
			p = "/" + p
		}
		a.sessions[idx].Path = p
	}
	if body.AccessKey != nil {
		a.sessions[idx].AccessKey = strings.TrimSpace(*body.AccessKey)
	}
	if body.Hidden != nil {
		a.sessions[idx].Hidden = *body.Hidden
		if *body.Hidden {
			delete(a.live, id)
		}
	}
	if err := a.saveLocked(); err != nil {
		writeJSON(w, http.StatusInternalServerError, map[string]string{"error": err.Error()})
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"session": a.sessions[idx], "sessions": a.sessions})
}

func (a *App) handleDeleteSession(w http.ResponseWriter, _ *http.Request, id int) {
	a.mu.Lock()
	defer a.mu.Unlock()
	if len(a.sessions) <= 1 {
		writeJSON(w, http.StatusBadRequest, map[string]string{"error": "keep at least one registered session"})
		return
	}
	idx := a.indexOfSession(id)
	if idx < 0 {
		writeJSON(w, http.StatusNotFound, map[string]string{"error": "session not found"})
		return
	}
	a.sessions = append(a.sessions[:idx], a.sessions[idx+1:]...)
	delete(a.live, id)
	if err := a.saveLocked(); err != nil {
		writeJSON(w, http.StatusInternalServerError, map[string]string{"error": err.Error()})
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"ok": true, "sessions": a.sessions})
}

func (a *App) handleSessionAction(w http.ResponseWriter, r *http.Request, id int, action string) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]string{"error": "method not allowed"})
		return
	}
	a.mu.Lock()
	defer a.mu.Unlock()
	idx := a.indexOfSession(id)
	if idx < 0 {
		writeJSON(w, http.StatusNotFound, map[string]string{"error": "session not found"})
		return
	}
	switch action {
	case "connect":
		host := strings.TrimSpace(a.sessions[idx].Host)
		if host == "" {
			writeJSON(w, http.StatusBadRequest, map[string]string{"error": "host is required"})
			return
		}
		a.sessions[idx].Hidden = false
		a.sessions[idx].Enabled = true
	case "disconnect":
		a.sessions[idx].Enabled = false
		delete(a.live, id)
	case "hide":
		a.sessions[idx].Hidden = true
		delete(a.live, id)
	case "show":
		a.sessions[idx].Hidden = false
	default:
		writeJSON(w, http.StatusNotFound, map[string]string{"error": "unknown action"})
		return
	}
	if err := a.saveLocked(); err != nil {
		writeJSON(w, http.StatusInternalServerError, map[string]string{"error": err.Error()})
		return
	}
	// Immediate probe when connecting.
	if action == "connect" {
		s := a.sessions[idx]
		a.mu.Unlock()
		slot := a.pollOne(s)
		a.mu.Lock()
		a.live[id] = slot
	}
	writeJSON(w, http.StatusOK, map[string]any{"session": a.sessions[idx], "sessions": a.sessions})
}

func (a *App) handleLive(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodGet {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]string{"error": "method not allowed"})
		return
	}
	a.mu.RLock()
	defer a.mu.RUnlock()
	writeJSON(w, http.StatusOK, map[string]any{"live": a.live})
}

func listenLocal() (net.Listener, string, error) {
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		return nil, "", err
	}
	addr := ln.Addr().(*net.TCPAddr)
	return ln, fmt.Sprintf("http://127.0.0.1:%d/", addr.Port), nil
}

func openUI(url string) error {
	if runtime.GOOS == "windows" {
		if err := openWebView(url); err == nil {
			return nil
		}
		// Fallback: default browser (still usable as a panel).
		return exec.Command("rundll32", "url.dll,FileProtocolHandler", url).Start()
	}
	switch runtime.GOOS {
	case "darwin":
		return exec.Command("open", url).Start()
	default:
		return exec.Command("xdg-open", url).Start()
	}
}

func main() {
	app := &App{
		live:      map[int]LiveSlot{},
		phoneLive: map[int]PhoneboxLiveSlot{},
		dataPath:  filepath.Join(exeDir(), "sessions.json"),
		client: &http.Client{
			Timeout: httpTimeout,
			Transport: &http.Transport{
				Proxy:               http.ProxyFromEnvironment,
				MaxIdleConns:        16,
				IdleConnTimeout:     30 * time.Second,
				TLSHandshakeTimeout: 2 * time.Second,
			},
		},
	}
	app.load()
	app.loadPhonebox()

	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	go app.pollLoop(ctx)

	sub, err := fs.Sub(uiFS, "ui")
	if err != nil {
		fatal(err)
	}

	pbSub, err := fs.Sub(phoneboxWwwFS, "phonebox-www")
	if err != nil {
		fatal(err)
	}

	mux := http.NewServeMux()
	mux.Handle("/", http.FileServer(http.FS(sub)))
	mux.Handle("/phonebox-www/", http.StripPrefix("/phonebox-www/", http.FileServer(http.FS(pbSub))))
	mux.HandleFunc("/api/version", func(w http.ResponseWriter, _ *http.Request) {
		app.mu.RLock()
		count := len(app.sessions)
		phoneCount := len(app.phonebox)
		app.mu.RUnlock()
		writeJSON(w, http.StatusOK, map[string]any{
			"name":             "PhoneBox Panel",
			"version":          appVersion(),
			"counter":          appCounter(),
			"sessions":         count,
			"phoneboxSessions": phoneCount,
			"max":              maxSessions,
		})
	})
	mux.HandleFunc("/api/mode", app.handleMode)
	mux.HandleFunc("/api/sessions", app.handleSessions)
	mux.HandleFunc("/api/sessions/", app.handleSession)
	mux.HandleFunc("/api/live", app.handleLive)
	mux.HandleFunc("/api/phonebox/sessions", app.handlePhoneboxSessions)
	mux.HandleFunc("/api/phonebox/sessions/", app.handlePhoneboxSession)
	mux.HandleFunc("/api/phonebox/live", app.handlePhoneboxLive)
	mux.HandleFunc("/api/phonebox/claim", app.handlePhoneboxClaim)
	mux.HandleFunc("/api/phonebox/agent/", app.handlePhoneboxAgentMount)
	mux.HandleFunc("/api/backup", app.handleBackup)
	mux.HandleFunc("/api/restore", app.handleRestore)
	mux.HandleFunc("/api/update/settings", app.handleUpdateSettings)
	mux.HandleFunc("/api/update/check", app.handleUpdateCheck)
	mux.HandleFunc("/api/update/download", app.handleUpdateDownload)
	mux.HandleFunc("/api/update/progress", app.handleUpdateProgress)
	mux.HandleFunc("/api/security", app.handleSecurity)
	mux.HandleFunc("/api/quit", app.handleQuit)

	app.refreshCloseLockFromSettings()

	ln, url, err := listenLocal()
	if err != nil {
		fatal(err)
	}

	server := &http.Server{Handler: mux}
	go func() {
		if err := server.Serve(ln); err != nil && !errors.Is(err, http.ErrServerClosed) {
			fmt.Fprintf(os.Stderr, "server error: %v\n", err)
			cancel()
		}
	}()

	fmt.Printf("PhoneBox Panel #%d (%s)\nUI: %s\nSessions file: %s\nPhonebox file: %s\n", appCounter(), appVersion(), url, app.dataPath, app.phoneboxPath())
	if err := openUI(url); err != nil {
		fmt.Fprintf(os.Stderr, "could not open UI automatically: %v\nOpen %s manually.\n", err, url)
		// Keep server running so the user can open the URL.
		select {}
	}

	// When WebView closes (Windows), openWebView returns and we exit.
	// Browser fallback: keep process alive until Ctrl+C / window close signal.
	if runtime.GOOS != "windows" {
		select {}
	}
	cancel()
	_ = server.Shutdown(context.Background())
}

func fatal(err error) {
	fmt.Fprintf(os.Stderr, "fatal: %v\n", err)
	os.Exit(1)
}
