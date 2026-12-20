package main

import (
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"sort"
	"strings"
	"sync/atomic"
	"time"
)

const defaultGithubRepo = "G-Tech-marksman/phonebox"
const defaultGithubBranch = "site"

// Stable downloads channel (same URLs as the previous C# PhoneBoxPanel updater).
const stablePanelVersionURL = "https://github.com/G-Tech-marksman/phonebox/releases/download/downloads/PhoneBoxPanel.version"
const stablePanelExeURL = "https://github.com/G-Tech-marksman/phonebox/releases/download/downloads/PhoneBoxPanel.exe"

type UpdateSettings struct {
	GithubRepo   string `json:"githubRepo"`
	GithubBranch string `json:"githubBranch"`
	GithubToken  string `json:"githubToken,omitempty"`
	/** Last UI mode: "gauges" | "phonebox". */
	LastMode string `json:"lastMode,omitempty"`
}

type UpdateSettingsPublic struct {
	GithubRepo   string `json:"githubRepo"`
	GithubBranch string `json:"githubBranch"`
	TokenSet     bool   `json:"tokenSet"`
}

type UpdateCheck struct {
	Current     string `json:"current"`
	Latest      string `json:"latest"`
	Tag         string `json:"tag,omitempty"`
	Branch      string `json:"branch,omitempty"`
	Newer       bool   `json:"newer"`
	AssetName   string `json:"assetName,omitempty"`
	Size        int64  `json:"size,omitempty"`
	HtmlURL     string `json:"htmlUrl,omitempty"`
	DownloadURL string `json:"downloadUrl,omitempty"`
	Hint        string `json:"hint"`
	TokenSet    bool   `json:"tokenSet"`
	Repo        string `json:"repo"`
}

func (a *App) settingsPath() string {
	return filepath.Join(exeDir(), "panel-settings.json")
}

func normalizeBranch(raw string) string {
	b := strings.TrimSpace(raw)
	b = strings.TrimPrefix(b, "refs/heads/")
	if b == "" {
		return defaultGithubBranch
	}
	return b
}

func (a *App) loadUpdateSettings() UpdateSettings {
	raw, err := os.ReadFile(a.settingsPath())
	s := UpdateSettings{GithubRepo: defaultGithubRepo, GithubBranch: defaultGithubBranch, LastMode: "phonebox"}
	if err != nil {
		return s
	}
	_ = json.Unmarshal(raw, &s)
	s.GithubRepo = normalizeRepo(s.GithubRepo)
	s.GithubBranch = normalizeBranch(s.GithubBranch)
	return s
}

func (a *App) saveUpdateSettings(s UpdateSettings) error {
	s.GithubRepo = normalizeRepo(s.GithubRepo)
	s.GithubBranch = normalizeBranch(s.GithubBranch)
	raw, err := json.MarshalIndent(s, "", "  ")
	if err != nil {
		return err
	}
	tmp := a.settingsPath() + ".tmp"
	if err := os.WriteFile(tmp, raw, 0o600); err != nil {
		return err
	}
	return os.Rename(tmp, a.settingsPath())
}

func normalizeRepo(raw string) string {
	r := strings.TrimSpace(raw)
	r = strings.TrimPrefix(r, "https://github.com/")
	r = strings.TrimPrefix(r, "http://github.com/")
	r = strings.TrimSuffix(r, ".git")
	r = strings.Trim(r, "/")
	if r == "" || !strings.Contains(r, "/") {
		return defaultGithubRepo
	}
	parts := strings.Split(r, "/")
	if len(parts) < 2 {
		return defaultGithubRepo
	}
	return parts[0] + "/" + parts[1]
}

func parseVersionParts(version string) []int {
	parts := strings.FieldsFunc(version, func(r rune) bool {
		return r == '.' || r == '+' || r == '_' || r == '-'
	})
	out := make([]int, 0, len(parts))
	for _, p := range parts {
		n := 0
		for _, ch := range p {
			if ch < '0' || ch > '9' {
				break
			}
			n = n*10 + int(ch-'0')
		}
		out = append(out, n)
	}
	return out
}

func compareVersions(a, b string) int {
	pa := parseVersionParts(a)
	pb := parseVersionParts(b)
	n := len(pa)
	if len(pb) > n {
		n = len(pb)
	}
	for i := 0; i < n; i++ {
		da, db := 0, 0
		if i < len(pa) {
			da = pa[i]
		}
		if i < len(pb) {
			db = pb[i]
		}
		if da < db {
			return -1
		}
		if da > db {
			return 1
		}
	}
	// Equal numeric core: prefer longer residual (gtech.66 > gtech.65).
	ra := residualVersion(a)
	rb := residualVersion(b)
	if ra < rb {
		return -1
	}
	if ra > rb {
		return 1
	}
	return 0
}

func residualVersion(version string) string {
	v := strings.TrimSpace(version)
	// Strip leading numeric dotted prefix, keep suffix like gtech.66
	i := 0
	for i < len(v) {
		ch := v[i]
		if (ch >= '0' && ch <= '9') || ch == '.' {
			i++
			continue
		}
		break
	}
	return strings.TrimLeft(v[i:], "-_+")
}

func (a *App) githubGET(url, token string) (*http.Response, error) {
	req, err := http.NewRequest(http.MethodGet, url, nil)
	if err != nil {
		return nil, err
	}
	req.Header.Set("Accept", "application/vnd.github+json")
	req.Header.Set("User-Agent", "PhoneBoxPanel/"+appVersion())
	if strings.TrimSpace(token) != "" {
		req.Header.Set("Authorization", "Bearer "+strings.TrimSpace(token))
	}
	client := &http.Client{Timeout: 20 * time.Second}
	return client.Do(req)
}

type ghRelease struct {
	TagName         string `json:"tag_name"`
	TargetCommitish string `json:"target_commitish"`
	HTMLURL         string `json:"html_url"`
	Draft           bool   `json:"draft"`
	Assets          []struct {
		Name               string `json:"name"`
		Size               int64  `json:"size"`
		BrowserDownloadURL string `json:"browser_download_url"`
		URL                string `json:"url"`
	} `json:"assets"`
}

func pickPanelExeAsset(rel ghRelease) (name string, size int64, browserURL, apiURL string, ok bool) {
	var bestIdx = -1
	for i, asset := range rel.Assets {
		n := strings.ToLower(asset.Name)
		if !strings.HasSuffix(n, ".exe") {
			continue
		}
		if n == "phoneboxpanel.exe" || strings.HasPrefix(n, "phoneboxpanel-") {
			return asset.Name, asset.Size, asset.BrowserDownloadURL, asset.URL, true
		}
		if bestIdx < 0 {
			bestIdx = i
		}
	}
	if bestIdx >= 0 {
		a := rel.Assets[bestIdx]
		return a.Name, a.Size, a.BrowserDownloadURL, a.URL, true
	}
	return "", 0, "", "", false
}

func (a *App) fetchStablePanelOffer(token string) (UpdateCheck, bool, error) {
	req, err := http.NewRequest(http.MethodGet, stablePanelVersionURL, nil)
	if err != nil {
		return UpdateCheck{}, false, err
	}
	req.Header.Set("User-Agent", "PhoneBoxPanel/"+appVersion())
	req.Header.Set("Cache-Control", "no-cache")
	if strings.TrimSpace(token) != "" {
		req.Header.Set("Authorization", "Bearer "+strings.TrimSpace(token))
	}
	client := &http.Client{Timeout: 15 * time.Second}
	res, err := client.Do(req)
	if err != nil {
		return UpdateCheck{}, false, err
	}
	defer res.Body.Close()
	if res.StatusCode >= 400 {
		return UpdateCheck{}, false, fmt.Errorf("stable version HTTP %d", res.StatusCode)
	}
	body, err := io.ReadAll(io.LimitReader(res.Body, 4096))
	if err != nil {
		return UpdateCheck{}, false, err
	}
	latest := strings.TrimSpace(string(body))
	if latest == "" {
		return UpdateCheck{}, false, fmt.Errorf("empty stable version")
	}
	current := appVersion()
	newer := compareVersions(latest, current) > 0
	hint := fmt.Sprintf("Stable downloads channel is %s. This panel is %s.", latest, current)
	if newer {
		hint = fmt.Sprintf("Update available: %s (downloads/PhoneBoxPanel.exe). You have %s.", latest, current)
	} else if compareVersions(latest, current) == 0 {
		hint = fmt.Sprintf("Up to date — stable downloads is %s.", latest)
	} else {
		hint = fmt.Sprintf("This panel (%s) is newer than stable downloads (%s).", current, latest)
	}
	return UpdateCheck{
		Current:     current,
		Latest:      latest,
		Tag:         "downloads",
		Branch:      "downloads",
		Newer:       newer,
		AssetName:   "PhoneBoxPanel.exe",
		DownloadURL: stablePanelExeURL,
		HtmlURL:     "https://github.com/G-Tech-marksman/phonebox/releases/tag/downloads",
		Hint:        hint,
		Repo:        defaultGithubRepo,
	}, true, nil
}

func (a *App) resolveLatestPanelRelease(settings UpdateSettings) (ghRelease, error) {
	ownerName := settings.GithubRepo
	parts := strings.Split(ownerName, "/")
	if len(parts) != 2 {
		return ghRelease{}, fmt.Errorf("invalid GitHub repo")
	}
	owner, name := parts[0], parts[1]
	token := strings.TrimSpace(settings.GithubToken)

	var out []ghRelease
	seen := map[string]bool{}
	add := func(rel ghRelease) {
		if rel.Draft || seen[rel.TagName] {
			return
		}
		if _, _, _, _, ok := pickPanelExeAsset(rel); !ok {
			return
		}
		seen[rel.TagName] = true
		out = append(out, rel)
	}

	for page := 1; page <= 5; page++ {
		listURL := fmt.Sprintf("https://api.github.com/repos/%s/%s/releases?per_page=100&page=%d", owner, name, page)
		res, err := a.githubGET(listURL, token)
		if err != nil {
			break
		}
		body, _ := io.ReadAll(io.LimitReader(res.Body, 4<<20))
		res.Body.Close()
		if res.StatusCode >= 400 {
			if page == 1 {
				return ghRelease{}, fmt.Errorf("GitHub releases HTTP %d — if the repo is private, save a read token (Update → Settings)", res.StatusCode)
			}
			break
		}
		var list []ghRelease
		if err := json.Unmarshal(body, &list); err != nil {
			break
		}
		if len(list) == 0 {
			break
		}
		for _, r := range list {
			add(r)
		}
	}

	if len(out) == 0 {
		return ghRelease{}, fmt.Errorf("no release with a PhoneBoxPanel EXE was found")
	}

	sort.SliceStable(out, func(i, j int) bool {
		return compareVersions(out[i].TagName, out[j].TagName) > 0
	})
	return out[0], nil
}

func (a *App) checkPanelUpdate() (UpdateCheck, error) {
	settings := a.loadUpdateSettings()
	current := appVersion()
	token := strings.TrimSpace(settings.GithubToken)

	if offer, ok, err := a.fetchStablePanelOffer(token); err == nil && ok {
		offer.TokenSet = token != ""
		offer.Repo = settings.GithubRepo
		return offer, nil
	}

	rel, err := a.resolveLatestPanelRelease(settings)
	if err != nil {
		return UpdateCheck{
			Current:  current,
			Hint:     err.Error(),
			TokenSet: token != "",
			Repo:     settings.GithubRepo,
			Branch:   settings.GithubBranch,
		}, err
	}
	latest := strings.TrimPrefix(strings.TrimSpace(rel.TagName), "v")
	assetName, size, browserURL, _, ok := pickPanelExeAsset(rel)
	if !ok {
		return UpdateCheck{}, fmt.Errorf("release has no EXE asset")
	}
	newer := compareVersions(latest, current) > 0
	hint := fmt.Sprintf("Latest on GitHub is %s. This panel is %s.", rel.TagName, current)
	if newer {
		hint = fmt.Sprintf("Update available: %s. You have %s.", latest, current)
	}
	return UpdateCheck{
		Current:     current,
		Latest:      latest,
		Tag:         rel.TagName,
		Branch:      settings.GithubBranch,
		Newer:       newer,
		AssetName:   assetName,
		Size:        size,
		HtmlURL:     rel.HTMLURL,
		DownloadURL: browserURL,
		Hint:        hint,
		TokenSet:    token != "",
		Repo:        settings.GithubRepo,
	}, nil
}

func (a *App) setUpdateProgress(p UpdateProgress) {
	a.progressMu.Lock()
	defer a.progressMu.Unlock()
	p.UpdatedAt = time.Now().UTC().Format(time.RFC3339)
	a.progress = p
}

func (a *App) snapshotUpdateProgress() UpdateProgress {
	a.progressMu.Lock()
	defer a.progressMu.Unlock()
	return a.progress
}

type countingReader struct {
	r     io.Reader
	total int64
	n     atomic.Int64
	on    func(written, total int64)
}

func (c *countingReader) Read(p []byte) (int, error) {
	n, err := c.r.Read(p)
	if n > 0 {
		written := c.n.Add(int64(n))
		if c.on != nil {
			c.on(written, c.total)
		}
	}
	return n, err
}

func (a *App) downloadPanelUpdate(apply bool) (map[string]any, error) {
	a.setUpdateProgress(UpdateProgress{
		Active:  true,
		Stage:   "resolving",
		Percent: 0,
		Message: "Looking up latest release…",
	})
	fail := func(err error) (map[string]any, error) {
		a.setUpdateProgress(UpdateProgress{
			Active:  false,
			Stage:   "error",
			Percent: a.snapshotUpdateProgress().Percent,
			Bytes:   a.snapshotUpdateProgress().Bytes,
			Total:   a.snapshotUpdateProgress().Total,
			Error:   err.Error(),
			Message: err.Error(),
		})
		return nil, err
	}

	info, err := a.checkPanelUpdate()
	if err != nil {
		return fail(err)
	}
	latest := info.Latest
	downloadURL := info.DownloadURL
	if downloadURL == "" {
		return fail(fmt.Errorf("no download URL"))
	}
	settings := a.loadUpdateSettings()
	token := strings.TrimSpace(settings.GithubToken)

	a.setUpdateProgress(UpdateProgress{
		Active:  true,
		Stage:   "downloading",
		Percent: 0,
		Total:   info.Size,
		Version: latest,
		Message: fmt.Sprintf("Downloading %s…", latest),
	})

	req, err := http.NewRequest(http.MethodGet, downloadURL, nil)
	if err != nil {
		return fail(err)
	}
	req.Header.Set("Accept", "application/octet-stream")
	req.Header.Set("User-Agent", "PhoneBoxPanel/"+appVersion())
	if token != "" {
		req.Header.Set("Authorization", "Bearer "+token)
	}
	client := &http.Client{
		Timeout: 5 * time.Minute,
		CheckRedirect: func(req *http.Request, via []*http.Request) error {
			if len(via) >= 10 {
				return fmt.Errorf("too many redirects")
			}
			if !strings.Contains(req.URL.Host, "github.com") {
				req.Header.Del("Authorization")
			}
			return nil
		},
	}
	res, err := client.Do(req)
	if err != nil {
		return fail(err)
	}
	defer res.Body.Close()
	if res.StatusCode >= 400 {
		return fail(fmt.Errorf("download HTTP %d", res.StatusCode))
	}

	total := info.Size
	if res.ContentLength > 0 {
		total = res.ContentLength
	}
	a.setUpdateProgress(UpdateProgress{
		Active:  true,
		Stage:   "downloading",
		Percent: 0,
		Total:   total,
		Version: latest,
		Message: fmt.Sprintf("Downloading %s…", latest),
	})

	dir := exeDir()
	versionedName := fmt.Sprintf("PhoneBoxPanel-%s.exe", latest)
	outPath := filepath.Join(dir, versionedName)
	tmpPath := filepath.Join(dir, "PhoneBoxPanel.tmp.exe")

	f, err := os.Create(tmpPath)
	if err != nil {
		return fail(err)
	}
	var lastPct int64 = -1
	src := &countingReader{
		r:     io.LimitReader(res.Body, 200<<20),
		total: total,
		on: func(written, tot int64) {
			pct := 0.0
			if tot > 0 {
				pct = (float64(written) / float64(tot)) * 100
				if pct > 99.5 {
					pct = 99.5
				}
			}
			rounded := int64(pct)
			if tot > 0 && rounded == lastPct && written < tot {
				return
			}
			lastPct = rounded
			a.setUpdateProgress(UpdateProgress{
				Active:  true,
				Stage:   "downloading",
				Percent: pct,
				Bytes:   written,
				Total:   tot,
				Version: latest,
				Message: fmt.Sprintf("Downloading %s… %d%%", latest, int(pct+0.5)),
			})
		},
	}
	written, err := io.Copy(f, src)
	closeErr := f.Close()
	if err != nil {
		_ = os.Remove(tmpPath)
		return fail(err)
	}
	if closeErr != nil {
		_ = os.Remove(tmpPath)
		return fail(closeErr)
	}
	if written < 1024 {
		_ = os.Remove(tmpPath)
		return fail(fmt.Errorf("downloaded file too small (%d bytes)", written))
	}

	a.setUpdateProgress(UpdateProgress{
		Active:  true,
		Stage:   "installing",
		Percent: 100,
		Bytes:   written,
		Total:   total,
		Version: latest,
		Message: fmt.Sprintf("Downloaded %s — preparing install…", latest),
	})

	_ = os.Remove(outPath)
	if err := copyFile(tmpPath, outPath); err != nil {
		outPath = tmpPath
	}

	result := map[string]any{
		"ok":        true,
		"version":   latest,
		"tag":       info.Tag,
		"path":      outPath,
		"size":      written,
		"assetName": info.AssetName,
		"expected":  info.Size,
		"applied":   false,
	}

	if !apply || runtime.GOOS != "windows" {
		result["hint"] = fmt.Sprintf("Downloaded %s to %s. Run that EXE to use the new version.", latest, filepath.Base(outPath))
		if outPath != tmpPath {
			_ = os.Remove(tmpPath)
		}
		a.setUpdateProgress(UpdateProgress{
			Active:  false,
			Stage:   "done",
			Percent: 100,
			Bytes:   written,
			Total:   total,
			Version: latest,
			Message: result["hint"].(string),
		})
		return result, nil
	}

	exePath, err := os.Executable()
	if err != nil {
		result["hint"] = fmt.Sprintf("Downloaded %s. Could not locate running EXE — open %s manually.", latest, filepath.Base(outPath))
		a.setUpdateProgress(UpdateProgress{
			Active: false, Stage: "done", Percent: 100, Bytes: written, Total: total, Version: latest, Message: result["hint"].(string),
		})
		return result, nil
	}
	exePath, _ = filepath.Abs(exePath)

	batPath := filepath.Join(dir, "apply-panel-update.bat")
	// Clear session stores on update (same policy as PhoneBox Panel gtech.64).
	bat := fmt.Sprintf("@echo off\r\n"+
		"rem Auto-generated by PhoneBox Panel\r\n"+
		"ping 127.0.0.1 -n 3 >nul\r\n"+
		"del /q \"%s\\sessions.json\" 2>nul\r\n"+
		"del /q \"%s\\phonebox-sessions.json\" 2>nul\r\n"+
		"move /y \"%s\" \"%s\"\r\n"+
		"if errorlevel 1 (\r\n"+
		"  echo Update failed — keep using the downloaded copy: %s\r\n"+
		"  start \"\" \"%s\"\r\n"+
		"  del \"%%~f0\"\r\n"+
		"  exit /b 1\r\n"+
		")\r\n"+
		"start \"\" \"%s\"\r\n"+
		"del \"%%~f0\"\r\n",
		dir, dir, tmpPath, exePath, outPath, outPath, exePath)
	if err := os.WriteFile(batPath, []byte(bat), 0o700); err != nil {
		result["hint"] = fmt.Sprintf("Downloaded %s to %s. Could not write apply script — run the new EXE manually.", latest, filepath.Base(outPath))
		a.setUpdateProgress(UpdateProgress{
			Active: false, Stage: "done", Percent: 100, Bytes: written, Total: total, Version: latest, Message: result["hint"].(string),
		})
		return result, nil
	}

	cmd := exec.Command("cmd", "/C", "start", "", batPath)
	cmd.Dir = dir
	if err := cmd.Start(); err != nil {
		result["hint"] = fmt.Sprintf("Downloaded %s to %s. Start apply-panel-update.bat manually after closing this app.", latest, filepath.Base(outPath))
		a.setUpdateProgress(UpdateProgress{
			Active: false, Stage: "done", Percent: 100, Bytes: written, Total: total, Version: latest, Message: result["hint"].(string),
		})
		return result, nil
	}

	result["applied"] = true
	result["restarting"] = true
	result["hint"] = fmt.Sprintf("Installing %s and restarting…", latest)
	a.setUpdateProgress(UpdateProgress{
		Active:  false,
		Stage:   "done",
		Percent: 100,
		Bytes:   written,
		Total:   total,
		Version: latest,
		Message: result["hint"].(string),
	})

	go func() {
		time.Sleep(600 * time.Millisecond)
		os.Exit(0)
	}()
	return result, nil
}

func copyFile(src, dst string) error {
	in, err := os.Open(src)
	if err != nil {
		return err
	}
	defer in.Close()
	out, err := os.Create(dst)
	if err != nil {
		return err
	}
	_, err = io.Copy(out, in)
	cerr := out.Close()
	if err != nil {
		return err
	}
	return cerr
}

func (a *App) handleUpdateSettings(w http.ResponseWriter, r *http.Request) {
	switch r.Method {
	case http.MethodGet:
		s := a.loadUpdateSettings()
		writeJSON(w, http.StatusOK, UpdateSettingsPublic{
			GithubRepo:   s.GithubRepo,
			GithubBranch: s.GithubBranch,
			TokenSet:     strings.TrimSpace(s.GithubToken) != "",
		})
	case http.MethodPut:
		var body struct {
			GithubRepo   *string `json:"githubRepo"`
			GithubBranch *string `json:"githubBranch"`
			GithubToken  *string `json:"githubToken"`
			ClearToken   bool    `json:"clearToken"`
		}
		if err := json.NewDecoder(io.LimitReader(r.Body, 1<<16)).Decode(&body); err != nil {
			writeJSON(w, http.StatusBadRequest, map[string]string{"error": "invalid JSON"})
			return
		}
		cur := a.loadUpdateSettings()
		if body.GithubRepo != nil {
			cur.GithubRepo = normalizeRepo(*body.GithubRepo)
		}
		if body.GithubBranch != nil {
			cur.GithubBranch = normalizeBranch(*body.GithubBranch)
		}
		if body.ClearToken {
			cur.GithubToken = ""
		} else if body.GithubToken != nil && strings.TrimSpace(*body.GithubToken) != "" {
			cur.GithubToken = strings.TrimSpace(*body.GithubToken)
		}
		if err := a.saveUpdateSettings(cur); err != nil {
			writeJSON(w, http.StatusInternalServerError, map[string]string{"error": err.Error()})
			return
		}
		writeJSON(w, http.StatusOK, UpdateSettingsPublic{
			GithubRepo:   cur.GithubRepo,
			GithubBranch: cur.GithubBranch,
			TokenSet:     strings.TrimSpace(cur.GithubToken) != "",
		})
	default:
		writeJSON(w, http.StatusMethodNotAllowed, map[string]string{"error": "method not allowed"})
	}
}

func (a *App) handleQuit(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]string{"error": "method not allowed"})
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"ok": true})
	go func() {
		time.Sleep(200 * time.Millisecond)
		os.Exit(0)
	}()
}

func (a *App) handleUpdateCheck(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodGet {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]string{"error": "method not allowed"})
		return
	}
	info, err := a.checkPanelUpdate()
	if err != nil {
		writeJSON(w, http.StatusBadGateway, map[string]any{
			"error":    err.Error(),
			"current":  info.Current,
			"hint":     info.Hint,
			"tokenSet": info.TokenSet,
			"repo":     info.Repo,
		})
		return
	}
	writeJSON(w, http.StatusOK, info)
}

func (a *App) handleUpdateDownload(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]string{"error": "method not allowed"})
		return
	}
	apply := true
	if q := r.URL.Query().Get("apply"); q != "" {
		apply = q == "1" || strings.EqualFold(q, "true")
	}
	var body struct {
		Apply *bool `json:"apply"`
	}
	_ = json.NewDecoder(io.LimitReader(r.Body, 1<<16)).Decode(&body)
	if body.Apply != nil {
		apply = *body.Apply
	}
	result, err := a.downloadPanelUpdate(apply)
	if err != nil {
		writeJSON(w, http.StatusBadGateway, map[string]string{"error": err.Error()})
		return
	}
	writeJSON(w, http.StatusOK, result)
}

func (a *App) handleUpdateProgress(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodGet {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]string{"error": "method not allowed"})
		return
	}
	writeJSON(w, http.StatusOK, a.snapshotUpdateProgress())
}
