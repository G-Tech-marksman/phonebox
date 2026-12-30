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
	"strconv"
	"strings"
	"sync/atomic"
	"time"
)

const defaultGithubRepo = "G-Tech-marksman/phonebox"
const defaultGithubBranch = "main"
const stablePanelExeURL = "https://github.com/G-Tech-marksman/phonebox/releases/download/downloads/PhoneBoxPanel.exe"
const stablePanelVersionURL = "https://github.com/G-Tech-marksman/phonebox/releases/download/downloads/PhoneBoxPanel.version"

// PhoneBoxPanel.version on the downloads channel is the Panel semver (e.g. 2.1.0).
// Older channels may still publish a bare integer counter.

type UpdateSettings struct {
	GithubRepo   string `json:"githubRepo"`
	GithubBranch string `json:"githubBranch"`
	GithubToken  string `json:"githubToken,omitempty"`
	/** Last UI mode: "gauges" | "phonebox". */
	LastMode string `json:"lastMode,omitempty"`
	/** Close / Exit lock: when enabled, Exit and title-bar close need this PIN. */
	ClosePinEnabled bool   `json:"closePinEnabled,omitempty"`
	ClosePinSalt    string `json:"closePinSalt,omitempty"`
	ClosePinHash    string `json:"closePinHash,omitempty"`
}

type UpdateSettingsPublic struct {
	GithubRepo   string `json:"githubRepo"`
	GithubBranch string `json:"githubBranch"`
	TokenSet     bool   `json:"tokenSet"`
}

type UpdateCheck struct {
	Current        string `json:"current"`
	Latest         string `json:"latest"`
	CurrentCounter int    `json:"currentCounter"`
	LatestCounter  int    `json:"latestCounter"`
	Tag            string `json:"tag,omitempty"`
	Branch         string `json:"branch,omitempty"`
	Newer          bool   `json:"newer"`
	AssetName      string `json:"assetName,omitempty"`
	Size           int64  `json:"size,omitempty"`
	HtmlURL        string `json:"htmlUrl,omitempty"`
	DownloadURL    string `json:"downloadUrl,omitempty"`
	Hint           string `json:"hint"`
	TokenSet       bool   `json:"tokenSet"`
	Repo           string `json:"repo"`
}

// parsePanelCounter reads a monotonic Panel counter from a downloads/.version body or tag label.
func parsePanelCounter(raw string) int {
	s := strings.TrimSpace(raw)
	s = strings.TrimPrefix(s, "v")
	s = strings.TrimPrefix(s, "V")
	if n, err := strconv.Atoi(s); err == nil && n > 0 {
		return n
	}
	// Fallback: last numeric run (e.g. 0.9.29-gtech.67 → 67).
	parts := strings.FieldsFunc(s, func(r rune) bool {
		return r == '.' || r == '-' || r == '_' || r == '+'
	})
	for i := len(parts) - 1; i >= 0; i-- {
		if n, err := strconv.Atoi(parts[i]); err == nil && n > 0 {
			return n
		}
	}
	return 0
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
	s := UpdateSettings{GithubRepo: defaultGithubRepo, GithubBranch: defaultGithubBranch}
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
	return 0
}

func versionFromPanelTag(tag string) string {
	m := strings.TrimSpace(tag)
	lower := strings.ToLower(m)
	if strings.HasPrefix(lower, "windows-panel-v") {
		return m[len("windows-panel-v"):]
	}
	if strings.HasPrefix(lower, "windows-panel-") {
		return m[len("windows-panel-"):]
	}
	return strings.TrimPrefix(m, "v")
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

func releaseMatchesBranch(rel ghRelease, branch string) bool {
	want := normalizeBranch(branch)
	got := strings.TrimSpace(rel.TargetCommitish)
	if got == "" {
		return true
	}
	got = strings.TrimPrefix(got, "refs/heads/")
	return strings.EqualFold(got, want)
}

func pickPanelExeAsset(rel ghRelease) (name string, size int64, browserURL, apiURL string, ok bool) {
	var bestIdx = -1
	for i, asset := range rel.Assets {
		n := strings.ToLower(asset.Name)
		if !strings.HasSuffix(n, ".exe") {
			continue
		}
		if strings.Contains(n, "phoneboxpanel") || strings.Contains(n, "phonebox-panel") ||
			strings.Contains(n, "ehelpdesk") || strings.Contains(n, "gauges") || strings.Contains(n, "windows-panel") {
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

func (a *App) resolveStableDownloadsRelease() (ghRelease, bool) {
	client := &http.Client{Timeout: 12 * time.Second}
	res, err := client.Get(stablePanelVersionURL)
	if err != nil {
		return ghRelease{}, false
	}
	defer res.Body.Close()
	if res.StatusCode >= 400 {
		return ghRelease{}, false
	}
	body, _ := io.ReadAll(io.LimitReader(res.Body, 4096))
	ver := strings.TrimSpace(string(body))
	ver = strings.TrimPrefix(ver, "v")
	ver = strings.TrimPrefix(ver, "V")
	if ver == "" {
		return ghRelease{}, false
	}
	// Prefer full semver (2.0.0+); integer counters still work for older channels.
	if parsePanelCounter(ver) < 1 && !strings.Contains(ver, ".") {
		return ghRelease{}, false
	}
	rel := ghRelease{
		// TagName carries the published Panel version (semver or integer counter).
		TagName: ver,
		HTMLURL: "https://github.com/G-Tech-marksman/phonebox/releases/tag/downloads",
	}
	rel.Assets = append(rel.Assets, struct {
		Name               string `json:"name"`
		Size               int64  `json:"size"`
		BrowserDownloadURL string `json:"browser_download_url"`
		URL                string `json:"url"`
	}{
		Name:               "PhoneBoxPanel.exe",
		Size:               0,
		BrowserDownloadURL: stablePanelExeURL,
		URL:                stablePanelExeURL,
	})
	return rel, true
}

func (a *App) resolveLatestPanelRelease(settings UpdateSettings) (ghRelease, error) {
	// Prefer the stable downloads channel (always the published PhoneBoxPanel.exe).
	if rel, ok := a.resolveStableDownloadsRelease(); ok {
		return rel, nil
	}

	ownerName := settings.GithubRepo
	parts := strings.Split(ownerName, "/")
	if len(parts) != 2 {
		return ghRelease{}, fmt.Errorf("invalid GitHub repo")
	}
	owner, name := parts[0], parts[1]
	token := strings.TrimSpace(settings.GithubToken)
	branch := normalizeBranch(settings.GithubBranch)

	var out []ghRelease
	seen := map[string]bool{}
	add := func(rel ghRelease) {
		if rel.Draft || seen[rel.TagName] {
			return
		}
		tag := strings.ToLower(rel.TagName)
		if tag == "downloads" {
			return
		}
		// PhoneBox version tags (v0.9.29-gtech.*) or legacy windows-panel-v*.
		if !(strings.HasPrefix(tag, "v") || strings.HasPrefix(tag, "windows-panel-v")) {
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
		return ghRelease{}, fmt.Errorf("no PhoneBoxPanel.exe release found (tried downloads/ and tagged releases)")
	}

	sort.SliceStable(out, func(i, j int) bool {
		cmp := compareVersions(versionFromPanelTag(out[i].TagName), versionFromPanelTag(out[j].TagName))
		if cmp != 0 {
			return cmp > 0
		}
		mi := releaseMatchesBranch(out[i], branch)
		mj := releaseMatchesBranch(out[j], branch)
		if mi != mj {
			return mi
		}
		return false
	})
	return out[0], nil
}

func (a *App) fetchReleaseByTag(owner, name, tag, token string) (ghRelease, error) {
	url := fmt.Sprintf("https://api.github.com/repos/%s/%s/releases/tags/%s", owner, name, tag)
	res, err := a.githubGET(url, token)
	if err != nil {
		return ghRelease{}, err
	}
	defer res.Body.Close()
	body, _ := io.ReadAll(io.LimitReader(res.Body, 2<<20))
	if res.StatusCode >= 400 {
		return ghRelease{}, fmt.Errorf("HTTP %d", res.StatusCode)
	}
	var rel ghRelease
	if err := json.Unmarshal(body, &rel); err != nil {
		return ghRelease{}, err
	}
	return rel, nil
}

func (a *App) checkPanelUpdate() (UpdateCheck, error) {
	settings := a.loadUpdateSettings()
	currentCounter := appCounter()
	currentLabel := strconv.Itoa(currentCounter)
	if currentCounter < 1 {
		currentLabel = appVersion()
	}
	rel, err := a.resolveLatestPanelRelease(settings)
	if err != nil {
		return UpdateCheck{
			Current:        currentLabel,
			CurrentCounter: currentCounter,
			Hint:           err.Error(),
			TokenSet:       strings.TrimSpace(settings.GithubToken) != "",
			Repo:           settings.GithubRepo,
			Branch:         settings.GithubBranch,
		}, err
	}
	latestLabel := versionFromPanelTag(rel.TagName)
	if latestLabel == "" {
		latestLabel = strings.TrimSpace(rel.TagName)
	}
	latestCounter := parsePanelCounter(rel.TagName)
	if latestCounter < 1 {
		latestCounter = parsePanelCounter(latestLabel)
	}
	assetName, size, browserURL, _, ok := pickPanelExeAsset(rel)
	if !ok {
		return UpdateCheck{}, fmt.Errorf("release has no EXE asset")
	}
	// Semver channel (2.0.0+): compare release labels. Integer counters remain for older builds.
	useSemver := strings.Contains(latestLabel, ".") || strings.Contains(appVersion(), ".")
	var newer bool
	if useSemver {
		newer = compareVersions(latestLabel, appVersion()) > 0
		currentLabel = appVersion()
	} else {
		newer = latestCounter > currentCounter
		if latestCounter >= 1 {
			latestLabel = strconv.Itoa(latestCounter)
		}
	}
	branchNote := settings.GithubBranch
	if strings.TrimSpace(rel.TargetCommitish) != "" {
		branchNote = strings.TrimPrefix(strings.TrimSpace(rel.TargetCommitish), "refs/heads/")
	}
	hint := fmt.Sprintf("Latest Panel is %s. This panel is %s.", latestLabel, currentLabel)
	if useSemver {
		if newer {
			hint = fmt.Sprintf("Update available: %s (you have %s).", latestLabel, currentLabel)
		} else if compareVersions(latestLabel, currentLabel) == 0 {
			hint = fmt.Sprintf("Up to date — Panel %s.", currentLabel)
		} else {
			hint = fmt.Sprintf("This panel (%s) is newer than published (%s).", currentLabel, latestLabel)
		}
	} else if latestCounter < 1 || currentCounter < 1 {
		hint = fmt.Sprintf("Could not compare versions (latest=%q current=%q).", latestLabel, currentLabel)
	} else if newer {
		hint = fmt.Sprintf("Update available: #%d (you have #%d).", latestCounter, currentCounter)
	} else if latestCounter == currentCounter {
		hint = fmt.Sprintf("Up to date — Panel counter #%d.", currentCounter)
	} else {
		hint = fmt.Sprintf("This panel (#%d) is newer than published (#%d).", currentCounter, latestCounter)
	}
	if branchNote != "" && !strings.EqualFold(rel.HTMLURL, "https://github.com/G-Tech-marksman/phonebox/releases/tag/downloads") {
		hint += fmt.Sprintf(" Release target: %s.", branchNote)
	}
	return UpdateCheck{
		Current:        currentLabel,
		Latest:         latestLabel,
		CurrentCounter: currentCounter,
		LatestCounter:  latestCounter,
		Tag:            rel.TagName,
		Branch:         branchNote,
		Newer:          newer,
		AssetName:      assetName,
		Size:           size,
		HtmlURL:        rel.HTMLURL,
		DownloadURL:    browserURL,
		Hint:           hint,
		TokenSet:       strings.TrimSpace(settings.GithubToken) != "",
		Repo:           settings.GithubRepo,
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

	settings := a.loadUpdateSettings()
	rel, err := a.resolveLatestPanelRelease(settings)
	if err != nil {
		return fail(err)
	}
	latest := versionFromPanelTag(rel.TagName)
	if latest == "" {
		latest = strings.TrimSpace(rel.TagName)
	}
	if !strings.Contains(latest, ".") {
		if c := parsePanelCounter(latest); c >= 1 {
			latest = strconv.Itoa(c)
		}
	}
	assetName, size, browserURL, apiURL, ok := pickPanelExeAsset(rel)
	if !ok {
		return fail(fmt.Errorf("release has no EXE asset"))
	}
	token := strings.TrimSpace(settings.GithubToken)

	downloadURL := browserURL
	accept := "application/octet-stream"
	if token != "" && apiURL != "" {
		// Authenticated asset download for private repos.
		downloadURL = apiURL
		accept = "application/octet-stream"
	}

	a.setUpdateProgress(UpdateProgress{
		Active:  true,
		Stage:   "downloading",
		Percent: 0,
		Total:   size,
		Version: latest,
		Message: fmt.Sprintf("Downloading Panel %s…", latest),
	})

	req, err := http.NewRequest(http.MethodGet, downloadURL, nil)
	if err != nil {
		return fail(err)
	}
	req.Header.Set("Accept", accept)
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
			// GitHub may redirect to objects.githubusercontent.com — keep auth only on api.github.com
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

	total := size
	if res.ContentLength > 0 {
		total = res.ContentLength
	}
	a.setUpdateProgress(UpdateProgress{
		Active:  true,
		Stage:   "downloading",
		Percent: 0,
		Total:   total,
		Version: latest,
		Message: fmt.Sprintf("Downloading Panel %s…", latest),
	})

	dir := exeDir()
	versionedName := fmt.Sprintf("PhoneBoxPanel-%s.exe", latest)
	if !strings.HasSuffix(strings.ToLower(assetName), ".exe") {
		assetName = versionedName
	}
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
				Message: fmt.Sprintf("Downloading Panel %s… %d%%", latest, int(pct+0.5)),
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
		Message: fmt.Sprintf("Downloaded Panel %s — preparing install…", latest),
	})

	// Keep a versioned copy next to the EXE.
	_ = os.Remove(outPath)
	if err := copyFile(tmpPath, outPath); err != nil {
		// Still allow apply from tmp if copy fails.
		outPath = tmpPath
	}

	result := map[string]any{
		"ok":      true,
		"version": latest,
		"counter": parsePanelCounter(latest),
		"tag":     rel.TagName,
		"path":    outPath,
		"size":    written,
		"assetName": assetName,
		"expected":  size,
		"applied":   false,
	}

	if !apply || runtime.GOOS != "windows" {
		result["hint"] = fmt.Sprintf("Downloaded Panel %s to %s. Run that EXE to use the new version.", latest, filepath.Base(outPath))
		// Clean tmp if we already have versioned copy.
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
		result["hint"] = fmt.Sprintf("Downloaded Panel %s. Could not locate running EXE — open %s manually.", latest, filepath.Base(outPath))
		a.setUpdateProgress(UpdateProgress{
			Active: false, Stage: "done", Percent: 100, Bytes: written, Total: total, Version: latest, Message: result["hint"].(string),
		})
		return result, nil
	}
	exePath, _ = filepath.Abs(exePath)

	// Keep sessions.json / phonebox-sessions.json next to the EXE across updates.
	batPath := filepath.Join(dir, "apply-panel-update.bat")
	bat := fmt.Sprintf("@echo off\r\n"+
		"rem Auto-generated by PhoneBox Panel\r\n"+
		"ping 127.0.0.1 -n 3 >nul\r\n"+
		"move /y \"%s\" \"%s\"\r\n"+
		"if errorlevel 1 (\r\n"+
		"  echo Update failed — keep using the downloaded copy: %s\r\n"+
		"  start \"\" \"%s\"\r\n"+
		"  del \"%%~f0\"\r\n"+
		"  exit /b 1\r\n"+
		")\r\n"+
		"start \"\" \"%s\"\r\n"+
		"del \"%%~f0\"\r\n",
		tmpPath, exePath, outPath, outPath, exePath)
	if err := os.WriteFile(batPath, []byte(bat), 0o700); err != nil {
		result["hint"] = fmt.Sprintf("Downloaded Panel %s to %s. Could not write apply script — run the new EXE manually.", latest, filepath.Base(outPath))
		a.setUpdateProgress(UpdateProgress{
			Active: false, Stage: "done", Percent: 100, Bytes: written, Total: total, Version: latest, Message: result["hint"].(string),
		})
		return result, nil
	}

	cmd := exec.Command("cmd", "/C", "start", "", batPath)
	cmd.Dir = dir
	if err := cmd.Start(); err != nil {
		result["hint"] = fmt.Sprintf("Downloaded Panel %s to %s. Start apply-panel-update.bat manually after closing this app.", latest, filepath.Base(outPath))
		a.setUpdateProgress(UpdateProgress{
			Active: false, Stage: "done", Percent: 100, Bytes: written, Total: total, Version: latest, Message: result["hint"].(string),
		})
		return result, nil
	}

	result["applied"] = true
	result["restarting"] = true
	result["hint"] = fmt.Sprintf("Installing Panel %s and restarting…", latest)
	a.setUpdateProgress(UpdateProgress{
		Active:  false,
		Stage:   "done",
		Percent: 100,
		Bytes:   written,
		Total:   total,
		Version: latest,
		Message: result["hint"].(string),
	})

	// Exit shortly so the bat can replace the EXE.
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
	var body struct {
		Pin string `json:"pin"`
	}
	_ = json.NewDecoder(io.LimitReader(r.Body, 1<<12)).Decode(&body)
	if a.loadUpdateSettings().closePinEnabled() {
		if !a.verifyClosePin(body.Pin) {
			writeJSON(w, http.StatusForbidden, map[string]string{"error": "PIN required to exit"})
			return
		}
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
			"error":          err.Error(),
			"current":        info.Current,
			"currentCounter": info.CurrentCounter,
			"hint":           info.Hint,
			"tokenSet":       info.TokenSet,
			"repo":           info.Repo,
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
