package main

import (
	"bytes"
	"crypto/sha256"
	"crypto/tls"
	"crypto/x509"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/url"
	"regexp"
	"strings"
	"time"
)

var (
	reFingerprint = regexp.MustCompile(`(?i)^[0-9a-f]{64}$`)
	rePairCode    = regexp.MustCompile(`^[A-Za-z0-9_-]{16,64}$`)
	reHostnameLabel = regexp.MustCompile(`^[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?$`)
)

// PairLink mirrors PhoneBox.Panel PairLink / Android AgentLink.PairLink.
type PairLink struct {
	Pc          string   `json:"pc"`
	Fingerprint string   `json:"fingerprint"`
	Port        int      `json:"port"`
	Hosts       []string `json:"hosts"`
	Code        string   `json:"code"`
}

func (l PairLink) Check() string {
	fp := strings.ToUpper(l.Fingerprint)
	if len(fp) < 8 {
		return fp
	}
	return fp[:4] + " " + fp[4:8]
}

func isAllowedPairHost(host string) bool {
	h := strings.TrimSpace(host)
	if h == "" || strings.EqualFold(h, "localhost") {
		return false
	}
	if ip := net.ParseIP(h); ip != nil {
		v4 := ip.To4()
		if v4 == nil {
			return false
		}
		if v4[0] == 127 || (v4[0] == 169 && v4[1] == 254) {
			return false
		}
		return true
	}
	if len(h) < 1 || len(h) > 253 {
		return false
	}
	for _, label := range strings.Split(h, ".") {
		if !reHostnameLabel.MatchString(label) {
			return false
		}
	}
	return true
}

func parsePairQuery(raw string) (*PairLink, error) {
	text := strings.TrimSpace(strings.TrimPrefix(raw, "#"))
	if text == "" {
		return nil, errors.New("empty pair query")
	}
	q := map[string]string{}
	for _, part := range strings.Split(text, "&") {
		i := strings.IndexByte(part, '=')
		if i <= 0 {
			continue
		}
		key := part[:i]
		val := strings.ReplaceAll(part[i+1:], "+", "%2B")
		if dec, err := url.QueryUnescape(val); err == nil {
			val = dec
		}
		q[key] = val
	}
	if q["v"] != "1" {
		return nil, errors.New("pair link must include v=1")
	}
	fp := strings.ToLower(strings.TrimSpace(q["fp"]))
	if !reFingerprint.MatchString(fp) {
		return nil, errors.New("pair link needs a 64-hex certificate fingerprint (fp=)")
	}
	port := 0
	if p, err := strconvAtoiSafe(q["port"]); err == nil {
		port = p
	}
	if port < 1 || port > 65535 {
		return nil, errors.New("pair link needs a valid port=")
	}
	code := strings.TrimSpace(q["c"])
	if !rePairCode.MatchString(code) {
		return nil, errors.New("pair link needs a one-time code (c=, 16–64 chars)")
	}
	hosts := []string{}
	for _, h := range strings.Split(q["h"], ",") {
		h = strings.TrimSpace(h)
		if isAllowedPairHost(h) {
			hosts = append(hosts, h)
		}
		if len(hosts) >= 8 {
			break
		}
	}
	if len(hosts) == 0 {
		return nil, errors.New("pair link needs at least one host (h=)")
	}
	pc := strings.TrimSpace(q["pc"])
	var b strings.Builder
	for _, r := range pc {
		if r >= ' ' {
			b.WriteRune(r)
		}
		if b.Len() >= 64 {
			break
		}
	}
	pc = strings.TrimSpace(b.String())
	if pc == "" {
		pc = "your computer"
	}
	return &PairLink{Pc: pc, Fingerprint: fp, Port: port, Hosts: hosts, Code: code}, nil
}

func strconvAtoiSafe(s string) (int, error) {
	n := 0
	if s == "" {
		return 0, errors.New("empty")
	}
	for _, ch := range s {
		if ch < '0' || ch > '9' {
			return 0, errors.New("not a number")
		}
		n = n*10 + int(ch-'0')
		if n > 65535 {
			return 0, errors.New("too large")
		}
	}
	return n, nil
}

// ParsePairLinkText parses phonebox://pair?…, https://host/pair#…, or raw query.
func ParsePairLinkText(raw string) (*PairLink, error) {
	s := strings.TrimSpace(raw)
	s = strings.Trim(s, "\"'<>")
	if s == "" {
		return nil, errors.New("paste a phonebox://pair link")
	}
	if strings.HasPrefix(strings.ToLower(s), "phonebox:") {
		u, err := url.Parse(s)
		if err != nil {
			return nil, fmt.Errorf("invalid phonebox link: %w", err)
		}
		host := strings.TrimSuffix(u.Hostname(), ".")
		if !strings.EqualFold(host, "pair") {
			return nil, errors.New("expected phonebox://pair?…")
		}
		q := strings.TrimPrefix(u.RawQuery, "")
		if q == "" {
			q = strings.TrimPrefix(u.Fragment, "")
		}
		return parsePairQuery(q)
	}
	if strings.HasPrefix(strings.ToLower(s), "http://") || strings.HasPrefix(strings.ToLower(s), "https://") {
		u, err := url.Parse(s)
		if err != nil {
			return nil, err
		}
		path := u.Path
		pairPath := path == "/pair" || path == "/pair/" || strings.HasPrefix(path, "/pair/") || strings.HasPrefix(path, "/phonebox/pair")
		if !pairPath {
			return nil, errors.New("HTTP pair page must be …/pair/#…")
		}
		frag := strings.TrimPrefix(u.Fragment, "")
		if frag == "" {
			frag = strings.TrimPrefix(u.RawQuery, "")
		}
		return parsePairQuery(frag)
	}
	return parsePairQuery(s)
}

type pairClaimResult struct {
	Token       string
	Fingerprint string
	Port        int
	Hosts       []string
	Scheme      string
	BaseURL     string
	Name        string
}

func (a *App) claimPairLink(link *PairLink) (*pairClaimResult, error) {
	if link == nil {
		return nil, errors.New("missing pair link")
	}
	body, _ := json.Marshal(map[string]string{"code": link.Code})
	var last error
	// HTTP-first with short timeouts (same hang fix as PhoneBox Panel gtech.65).
	for _, host := range link.Hosts {
		for _, scheme := range []string{"http", "https"} {
			base := fmt.Sprintf("%s://%s:%d", scheme, host, link.Port)
			res, err := a.postPairClaim(base, scheme == "https", link.Fingerprint, body)
			if err != nil {
				last = err
				msg := err.Error()
				if strings.Contains(strings.ToLower(msg), "rejected") ||
					strings.Contains(strings.ToLower(msg), "mismatch") ||
					strings.Contains(strings.ToLower(msg), "fingerprint") {
					return nil, err
				}
				continue
			}
			res.Name = link.Pc
			res.Scheme = scheme
			res.BaseURL = base
			if res.Port < 1 {
				res.Port = link.Port
			}
			hosts := append([]string{}, link.Hosts...)
			for _, h := range res.Hosts {
				if isAllowedPairHost(h) && !containsStr(hosts, h) {
					hosts = append(hosts, h)
				}
			}
			if len(hosts) > 8 {
				hosts = hosts[:8]
			}
			res.Hosts = hosts
			if res.Fingerprint == "" {
				res.Fingerprint = link.Fingerprint
			}
			return res, nil
		}
	}
	if last == nil {
		last = errors.New("unable to reach agent for pairing")
	}
	return nil, last
}

func containsStr(list []string, v string) bool {
	for _, x := range list {
		if strings.EqualFold(x, v) {
			return true
		}
	}
	return false
}

func (a *App) postPairClaim(base string, httpsPin bool, expectedFp string, body []byte) (*pairClaimResult, error) {
	client := &http.Client{Timeout: 3 * time.Second}
	if httpsPin {
		fp := strings.ToLower(strings.TrimSpace(expectedFp))
		client.Transport = &http.Transport{
			TLSClientConfig: &tls.Config{
				MinVersion:         tls.VersionTLS12,
				InsecureSkipVerify: true, //nolint:gosec // pin leaf SHA-256 below (PhoneBox agent self-signed)
				VerifyPeerCertificate: func(rawCerts [][]byte, _ [][]*x509.Certificate) error {
					if len(rawCerts) == 0 {
						return errors.New("no server certificate")
					}
					sum := sha256.Sum256(rawCerts[0])
					got := hex.EncodeToString(sum[:])
					if !strings.EqualFold(got, fp) {
						return fmt.Errorf("certificate fingerprint mismatch (got %s…)", got[:8])
					}
					return nil
				},
			},
			Proxy: http.ProxyFromEnvironment,
		}
	} else {
		client.Transport = &http.Transport{Proxy: http.ProxyFromEnvironment}
	}

	req, err := http.NewRequest(http.MethodPost, base+"/api/pair/claim", bytes.NewReader(body))
	if err != nil {
		return nil, err
	}
	req.Header.Set("Content-Type", "application/json")
	req.Header.Set("X-PhoneBox-Model", "PhoneBox-Panel")
	req.Header.Set("X-PhoneBox-App", appVersion())
	req.Header.Set("X-PhoneBox-Device", "phonebox-windows-panel")
	req.Header.Set("X-PhoneBox-Panel", "1")

	res, err := client.Do(req)
	if err != nil {
		return nil, err
	}
	defer res.Body.Close()
	raw, _ := io.ReadAll(io.LimitReader(res.Body, 1<<20))
	if res.StatusCode == 403 {
		return nil, errors.New("pairing code rejected (expired or already used)")
	}
	if res.StatusCode < 200 || res.StatusCode >= 300 {
		msg := strings.TrimSpace(string(raw))
		if len(msg) > 200 {
			msg = msg[:200] + "…"
		}
		if msg == "" {
			msg = fmt.Sprintf("HTTP %d", res.StatusCode)
		}
		return nil, fmt.Errorf("claim failed (%d): %s", res.StatusCode, msg)
	}
	var payload struct {
		Token       string   `json:"token"`
		Fingerprint string   `json:"fingerprint"`
		Port        int      `json:"port"`
		Hosts       []string `json:"hosts"`
		PC          string   `json:"pc"`
	}
	if err := json.Unmarshal(raw, &payload); err != nil {
		return nil, errors.New("invalid claim JSON from agent")
	}
	if strings.TrimSpace(payload.Token) == "" {
		return nil, errors.New("claim response missing token")
	}
	if fp := strings.TrimSpace(payload.Fingerprint); fp != "" &&
		!strings.EqualFold(fp, expectedFp) {
		return nil, errors.New("certificate fingerprint mismatch")
	}
	return &pairClaimResult{
		Token:       payload.Token,
		Fingerprint: strings.ToLower(strings.TrimSpace(payload.Fingerprint)),
		Port:        payload.Port,
		Hosts:       payload.Hosts,
		Name:        payload.PC,
	}, nil
}

func (a *App) probePhoneboxAuthenticated(s PhoneboxSession) PhoneboxLiveSlot {
	url := a.phoneboxURL(s)
	slot := PhoneboxLiveSlot{URL: url, At: time.Now().UTC().Format(time.RFC3339), Paired: strings.TrimSpace(s.Token) != ""}
	if !s.Enabled {
		slot.Error = "disconnected"
		return slot
	}
	token := strings.TrimSpace(s.Token)
	hosts := s.Hosts
	if len(hosts) == 0 && s.Host != "" {
		hosts = []string{s.Host}
	}
	schemes := []string{s.Scheme, "http", "https"}
	seenScheme := map[string]bool{}
	var last error
	for _, host := range hosts {
		for _, scheme := range schemes {
			scheme = strings.ToLower(strings.TrimSpace(scheme))
			if scheme != "https" {
				scheme = "http"
			}
			if seenScheme[scheme+"|"+host] {
				continue
			}
			seenScheme[scheme+"|"+host] = true
			base := fmt.Sprintf("%s://%s:%d", scheme, host, s.Port)
			pin := scheme == "https" && token != "" && reFingerprint.MatchString(s.Fingerprint)
			ok, err := a.pingAgentAPI(base, token, s.Fingerprint, pin)
			if err != nil {
				last = err
				continue
			}
			if ok {
				slot.OK = true
				slot.URL = base + phoneboxDefaultPath
				slot.Scheme = scheme
				slot.Host = host
				// Full desk UI (phonebox-www) fetches /api/state itself via the agent proxy.
				return slot
			}
		}
	}
	if last != nil {
		slot.Error = last.Error()
	} else {
		slot.Error = "agent unreachable"
	}
	return slot
}

func agentHTTPClient(expectedFp string, pin bool, timeout time.Duration) *http.Client {
	client := &http.Client{Timeout: timeout}
	if !pin {
		client.Transport = &http.Transport{Proxy: http.ProxyFromEnvironment}
		return client
	}
	fp := strings.ToLower(strings.TrimSpace(expectedFp))
	client.Transport = &http.Transport{
		TLSClientConfig: &tls.Config{
			MinVersion:         tls.VersionTLS12,
			InsecureSkipVerify: true, //nolint:gosec // pin leaf SHA-256 (PhoneBox agent self-signed)
			VerifyPeerCertificate: func(rawCerts [][]byte, _ [][]*x509.Certificate) error {
				if len(rawCerts) == 0 {
					return errors.New("no cert")
				}
				sum := sha256.Sum256(rawCerts[0])
				got := hex.EncodeToString(sum[:])
				if !strings.EqualFold(got, fp) {
					return errors.New("fingerprint mismatch")
				}
				return nil
			},
		},
		Proxy: http.ProxyFromEnvironment,
	}
	return client
}

func (a *App) fetchAgentJSON(base, path, token, expectedFp string, pin bool) (json.RawMessage, error) {
	client := agentHTTPClient(expectedFp, pin, 8*time.Second)
	req, err := http.NewRequest(http.MethodGet, strings.TrimRight(base, "/")+path, nil)
	if err != nil {
		return nil, err
	}
	req.Header.Set("Cache-Control", "no-store")
	req.Header.Set("Accept", "application/json")
	req.Header.Set("X-PhoneBox-Panel", "1")
	req.Header.Set("X-PhoneBox-App", appVersion())
	req.Header.Set("X-PhoneBox-Device", "phonebox-windows-panel")
	req.Header.Set("X-PhoneBox-Model", "PhoneBox-Panel")
	if token != "" {
		req.Header.Set("Authorization", "Bearer "+token)
	}
	res, err := client.Do(req)
	if err != nil {
		return nil, err
	}
	defer res.Body.Close()
	raw, err := io.ReadAll(io.LimitReader(res.Body, 2<<20))
	if err != nil {
		return nil, err
	}
	if res.StatusCode == 401 || res.StatusCode == 403 {
		return nil, fmt.Errorf("HTTP %d (token refused)", res.StatusCode)
	}
	if res.StatusCode < 200 || res.StatusCode >= 300 {
		msg := strings.TrimSpace(string(raw))
		if len(msg) > 160 {
			msg = msg[:160] + "…"
		}
		if msg == "" {
			msg = fmt.Sprintf("HTTP %d", res.StatusCode)
		}
		return nil, errors.New(msg)
	}
	if !json.Valid(raw) {
		return nil, errors.New("agent returned non-JSON")
	}
	return json.RawMessage(raw), nil
}

func (a *App) pingAgentAPI(base, token, expectedFp string, pin bool) (bool, error) {
	client := agentHTTPClient(expectedFp, pin, 8*time.Second)
	// Prefer phone API paths allowed over LAN (PhoneBox panel probes /api/status loosely).
	for _, path := range []string{"/api/config", "/api/state", "/api/status"} {
		req, err := http.NewRequest(http.MethodGet, base+path, nil)
		if err != nil {
			return false, err
		}
		req.Header.Set("Cache-Control", "no-store")
		req.Header.Set("X-PhoneBox-Panel", "1")
		req.Header.Set("X-PhoneBox-App", appVersion())
		if token != "" {
			req.Header.Set("Authorization", "Bearer "+token)
		}
		res, err := client.Do(req)
		if err != nil {
			return false, err
		}
		_, _ = io.Copy(io.Discard, io.LimitReader(res.Body, 1<<16))
		res.Body.Close()
		if res.StatusCode >= 200 && res.StatusCode < 500 {
			return true, nil
		}
		if res.StatusCode == 401 || res.StatusCode == 403 {
			return false, fmt.Errorf("HTTP %d (token refused)", res.StatusCode)
		}
	}
	return false, errors.New("no usable agent API")
}

// handlePhoneboxAgentProxy GET /api/phonebox/sessions/:id/{state|config|quotas}
// Proxies PhoneBox agent API with the stored Bearer token (mirrors PhoneBox.Panel AgentClient.ProxyAsync).
func (a *App) handlePhoneboxAgentProxy(w http.ResponseWriter, r *http.Request, id int, resource string) {
	if r.Method != http.MethodGet {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]string{"error": "method not allowed"})
		return
	}
	path := "/api/" + resource
	a.mu.RLock()
	idx := a.indexOfPhonebox(id)
	if idx < 0 {
		a.mu.RUnlock()
		writeJSON(w, http.StatusNotFound, map[string]string{"error": "session not found"})
		return
	}
	s := a.phonebox[idx]
	a.mu.RUnlock()

	token := strings.TrimSpace(s.Token)
	if token == "" {
		writeJSON(w, http.StatusBadRequest, map[string]string{"error": "not paired — claim a phonebox://pair link first"})
		return
	}
	if !s.Enabled {
		writeJSON(w, http.StatusBadRequest, map[string]string{"error": "session disconnected"})
		return
	}

	hosts := s.Hosts
	if len(hosts) == 0 && s.Host != "" {
		hosts = []string{s.Host}
	}
	schemes := []string{s.Scheme, "http", "https"}
	seen := map[string]bool{}
	var last error
	for _, host := range hosts {
		for _, scheme := range schemes {
			scheme = strings.ToLower(strings.TrimSpace(scheme))
			if scheme != "https" {
				scheme = "http"
			}
			key := scheme + "|" + host
			if seen[key] {
				continue
			}
			seen[key] = true
			base := fmt.Sprintf("%s://%s:%d", scheme, host, s.Port)
			pin := scheme == "https" && reFingerprint.MatchString(s.Fingerprint)
			raw, err := a.fetchAgentJSON(base, path, token, s.Fingerprint, pin)
			if err != nil {
				last = err
				continue
			}
			w.Header().Set("Content-Type", "application/json")
			w.Header().Set("Cache-Control", "no-store")
			w.WriteHeader(http.StatusOK)
			_, _ = w.Write(raw)
			return
		}
	}
	msg := "agent unreachable"
	if last != nil {
		msg = last.Error()
	}
	writeJSON(w, http.StatusBadGateway, map[string]string{"error": msg})
}

// handlePhoneboxClaim POST /api/phonebox/claim — trades one-time code for Wi-Fi token (PhoneBox protocol).
func (a *App) handlePhoneboxClaim(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]string{"error": "method not allowed"})
		return
	}
	var body struct {
		Link        string   `json:"link"`
		Name        string   `json:"name"`
		Host        string   `json:"host"`
		Hosts       []string `json:"hosts"`
		Port        int      `json:"port"`
		Fingerprint string   `json:"fingerprint"`
		Code        string   `json:"code"`
		SessionID   *int     `json:"sessionId"`
	}
	if err := json.NewDecoder(io.LimitReader(r.Body, 1<<16)).Decode(&body); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]string{"error": "invalid JSON"})
		return
	}

	var link *PairLink
	var err error
	if strings.TrimSpace(body.Link) != "" {
		link, err = ParsePairLinkText(body.Link)
		if err != nil {
			writeJSON(w, http.StatusBadRequest, map[string]string{"error": err.Error()})
			return
		}
		// Typed host/port override addresses in the link (same as PhoneBox panel).
		if h := strings.TrimSpace(body.Host); isAllowedPairHost(h) {
			link.Hosts = []string{h}
		} else if len(body.Hosts) > 0 {
			clean := []string{}
			for _, h := range body.Hosts {
				if isAllowedPairHost(h) {
					clean = append(clean, strings.TrimSpace(h))
				}
			}
			if len(clean) > 0 {
				link.Hosts = clean
			}
		}
		if body.Port >= 1 && body.Port <= 65535 {
			link.Port = body.Port
		}
		if n := strings.TrimSpace(body.Name); n != "" {
			link.Pc = n
		}
	} else {
		link = &PairLink{
			Pc:          strings.TrimSpace(body.Name),
			Fingerprint: strings.ToLower(strings.TrimSpace(body.Fingerprint)),
			Port:        body.Port,
			Code:        strings.TrimSpace(body.Code),
		}
		if h := strings.TrimSpace(body.Host); h != "" {
			link.Hosts = []string{h}
		}
		for _, h := range body.Hosts {
			if isAllowedPairHost(h) {
				link.Hosts = append(link.Hosts, strings.TrimSpace(h))
			}
		}
		if link.Pc == "" {
			link.Pc = "your computer"
		}
		if !reFingerprint.MatchString(link.Fingerprint) {
			writeJSON(w, http.StatusBadRequest, map[string]string{"error": "fingerprint must be 64 hex characters"})
			return
		}
		if !rePairCode.MatchString(link.Code) {
			writeJSON(w, http.StatusBadRequest, map[string]string{"error": "pairing code must be 16–64 characters (A–Z, 0–9, _-)"})
			return
		}
		if link.Port < 1 || link.Port > 65535 {
			writeJSON(w, http.StatusBadRequest, map[string]string{"error": "port must be 1–65535"})
			return
		}
		if len(link.Hosts) == 0 {
			writeJSON(w, http.StatusBadRequest, map[string]string{"error": "host is required"})
			return
		}
	}

	claimed, err := a.claimPairLink(link)
	if err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]string{"error": err.Error()})
		return
	}

	a.mu.Lock()
	defer a.mu.Unlock()

	if len(claimed.Hosts) == 0 {
		claimed.Hosts = append([]string{}, link.Hosts...)
	}
	host := claimed.Hosts[0]
	name := strings.TrimSpace(claimed.Name)
	if name == "" {
		name = link.Pc
	}

	fp := claimed.Fingerprint
	if fp == "" {
		fp = link.Fingerprint
	}
	fp = strings.ToLower(strings.TrimSpace(fp))

	var session PhoneboxSession
	updateIdx := -1
	if body.SessionID != nil {
		// Explicit edit of one slot (may retarget that row to a different agent).
		updateIdx = a.indexOfPhonebox(*body.SessionID)
		if updateIdx < 0 {
			writeJSON(w, http.StatusNotFound, map[string]string{"error": "session not found"})
			return
		}
		session = a.phonebox[updateIdx]
	} else if fp != "" {
		// Same cert fingerprint → upsert that PC (PhoneBox Panel Upsert by id=fp).
		// Do not touch other sessions.
		for i := range a.phonebox {
			if strings.EqualFold(strings.TrimSpace(a.phonebox[i].Fingerprint), fp) {
				updateIdx = i
				session = a.phonebox[i]
				break
			}
		}
	}
	if updateIdx < 0 {
		if len(a.phonebox) >= maxSessions {
			writeJSON(w, http.StatusBadRequest, map[string]string{
				"error": fmt.Sprintf("maximum of %d sessions reached", maxSessions),
			})
			return
		}
		session = newPhoneboxSession(a.nextPhoneboxIDLocked())
	}

	session.Name = name
	session.Scheme = claimed.Scheme
	if session.Scheme == "" {
		session.Scheme = "http"
	}
	session.Host = host
	session.Hosts = claimed.Hosts
	session.Port = claimed.Port
	if session.Port < 1 {
		session.Port = link.Port
	}
	session.Path = phoneboxDefaultPath
	session.Token = claimed.Token
	session.Fingerprint = fp
	session.Enabled = true
	session.Hidden = false
	session.Paired = true

	if updateIdx >= 0 {
		a.phonebox[updateIdx] = session
	} else {
		a.phonebox = append(a.phonebox, session)
	}
	if err := a.savePhoneboxLocked(); err != nil {
		writeJSON(w, http.StatusInternalServerError, map[string]string{"error": err.Error()})
		return
	}
	slot := a.probePhoneboxAuthenticated(session)
	a.phoneLive[session.ID] = slot

	writeJSON(w, http.StatusOK, map[string]any{
		"session": publicPhonebox(session),
		"sessions": publicPhoneboxList(a.phonebox),
		"check":   link.Check(),
		"live":    slot,
		"hint":    "Paired with PhoneBox agent (token stored). Confirm code matched Settings.",
	})
}
