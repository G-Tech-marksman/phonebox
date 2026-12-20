package main

import (
	"crypto/sha256"
	"crypto/tls"
	"crypto/x509"
	"encoding/hex"
	"errors"
	"fmt"
	"io"
	"net/http"
	"strconv"
	"strings"
	"time"
)

// handlePhoneboxAgentMount proxies /api/phonebox/agent/{id}/… to the paired agent
// (same role as PhoneBox.Panel AgentClient.ProxyAsync + /agent/*).
func (a *App) handlePhoneboxAgentMount(w http.ResponseWriter, r *http.Request) {
	rest := strings.TrimPrefix(r.URL.Path, "/api/phonebox/agent/")
	parts := strings.SplitN(rest, "/", 2)
	if len(parts) < 1 || parts[0] == "" {
		writeJSON(w, http.StatusNotFound, map[string]string{"error": "not found"})
		return
	}
	id, err := strconv.Atoi(parts[0])
	if err != nil || id < 1 {
		writeJSON(w, http.StatusNotFound, map[string]string{"error": "not found"})
		return
	}
	agentPath := "/"
	if len(parts) == 2 && parts[1] != "" {
		agentPath = "/" + parts[1]
	}
	if r.URL.RawQuery != "" {
		agentPath += "?" + r.URL.RawQuery
	}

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
		writeJSON(w, http.StatusUnauthorized, map[string]string{"error": "not paired"})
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
			err := a.proxyAgentRequest(w, r, base, agentPath, token, s.Fingerprint, pin)
			if err == nil {
				return
			}
			last = err
		}
	}
	msg := "agent unreachable"
	if last != nil {
		msg = last.Error()
	}
	writeJSON(w, http.StatusBadGateway, map[string]string{"error": msg})
}

func (a *App) proxyAgentRequest(w http.ResponseWriter, r *http.Request, base, agentPath, token, expectedFp string, pin bool) error {
	isStream := strings.HasPrefix(strings.SplitN(agentPath, "?", 2)[0], "/api/stream")
	timeout := 30 * time.Second
	if isStream {
		timeout = 0 // no overall timeout; SSE is long-lived
	}
	client := &http.Client{Timeout: timeout}
	if pin {
		fp := strings.ToLower(strings.TrimSpace(expectedFp))
		client.Transport = &http.Transport{
			TLSClientConfig: &tls.Config{
				MinVersion:         tls.VersionTLS12,
				InsecureSkipVerify: true, //nolint:gosec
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
			// For SSE keep connection alive.
			ResponseHeaderTimeout: 15 * time.Second,
		}
	} else {
		client.Transport = &http.Transport{
			Proxy:                 http.ProxyFromEnvironment,
			ResponseHeaderTimeout: 15 * time.Second,
		}
	}

	url := strings.TrimRight(base, "/") + agentPath
	var bodyReader io.Reader
	if r.Body != nil && r.Method != http.MethodGet && r.Method != http.MethodHead {
		bodyReader = io.LimitReader(r.Body, 8<<20)
	}
	req, err := http.NewRequestWithContext(r.Context(), r.Method, url, bodyReader)
	if err != nil {
		return err
	}
	if ct := r.Header.Get("Content-Type"); ct != "" {
		req.Header.Set("Content-Type", ct)
	}
	req.Header.Set("Accept", r.Header.Get("Accept"))
	if req.Header.Get("Accept") == "" {
		req.Header.Set("Accept", "*/*")
	}
	req.Header.Set("Authorization", "Bearer "+token)
	req.Header.Set("X-PhoneBox-Panel", "1")
	req.Header.Set("X-PhoneBox-App", appVersion())
	req.Header.Set("X-PhoneBox-Device", "ehelpdesk-windows-panel")
	req.Header.Set("X-PhoneBox-Model", "PhoneBox-Panel")
	if d := r.Header.Get("X-PhoneBox-Device"); d != "" {
		req.Header.Set("X-PhoneBox-Device", d)
	}

	res, err := client.Do(req)
	if err != nil {
		return err
	}
	defer res.Body.Close()

	for _, h := range []string{"Content-Type", "Cache-Control", "Content-Disposition"} {
		if v := res.Header.Get(h); v != "" {
			w.Header().Set(h, v)
		}
	}
	if isStream {
		w.Header().Set("Cache-Control", "no-cache")
		w.Header().Set("Connection", "keep-alive")
		if w.Header().Get("Content-Type") == "" {
			w.Header().Set("Content-Type", "text/event-stream")
		}
	}
	w.WriteHeader(res.StatusCode)

	if isStream {
		flusher, ok := w.(http.Flusher)
		buf := make([]byte, 32*1024)
		for {
			n, readErr := res.Body.Read(buf)
			if n > 0 {
				if _, werr := w.Write(buf[:n]); werr != nil {
					return nil
				}
				if ok {
					flusher.Flush()
				}
			}
			if readErr != nil {
				return nil
			}
		}
	}

	_, _ = io.Copy(w, io.LimitReader(res.Body, 32<<20))
	return nil
}
