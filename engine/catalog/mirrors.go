package catalog

import (
	"context"
	"encoding/json"
	"io"
	"net/http"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"time"
)

// Jackett supplies availability, never arbitrary request destinations.
// A new origin requires reviewing its owner and HTML compatibility first.
type mirrorPolicy struct {
	id      string
	allowed []string
}

var mirrors = map[string]mirrorPolicy{
	"RuTor": {"rutor", []string{"https://rutor.info", "https://rutor.is"}},
}

const definitions = "https://raw.githubusercontent.com/Jackett/Jackett/master/src/Jackett.Common/Definitions/"

type mirrorState struct {
	Active    []string
	Refresh   time.Time
	Preferred string
	Until     time.Time
}

// Parse only the simple top-level links list. Ignore legacy links, templates,
// credentials, paths and all other fields in the downloaded definition.
func (m mirrorPolicy) links(body string) []string {
	id, inside := false, false
	var result []string
	for _, line := range strings.Split(body, "\n") {
		line = strings.TrimRight(line, "\r ")
		if line == "" || strings.HasPrefix(strings.TrimSpace(line), "#") {
			continue
		}
		if !inside {
			if line == "id: "+m.id {
				id = true
			}
			if line == "links:" && id {
				inside = true
			}
			continue
		}
		if !strings.HasPrefix(line, "  - ") {
			break
		}
		raw, _, _ := strings.Cut(strings.TrimPrefix(line, "  - "), " #")
		result = append(result, strings.TrimSuffix(strings.TrimSpace(raw), "/"))
	}
	return m.safe(result)
}
func (m mirrorPolicy) safe(values []string) []string {
	var result []string
	for _, host := range m.allowed {
		for _, value := range values {
			if value == host {
				result = append(result, host)
				break
			}
		}
	}
	return result
}
func (m mirrorPolicy) refresh(ctx context.Context) []string {
	ctx, cancel := context.WithTimeout(ctx, 1200*time.Millisecond)
	defer cancel()
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, definitions+m.id+".yml", nil)
	if err != nil {
		return nil
	}
	res, err := client.Do(req)
	if err != nil {
		return nil
	}
	defer res.Body.Close()
	if res.StatusCode != 200 {
		return nil
	}
	data, err := io.ReadAll(io.LimitReader(res.Body, 65537))
	if err != nil || len(data) > 65536 {
		return nil
	}
	return m.links(string(data))
}

func (m mirrorPolicy) load(path string, now time.Time) mirrorState {
	var state mirrorState
	if path != "" {
		if b, err := os.ReadFile(path); err == nil && len(b) <= 4096 {
			if json.Unmarshal(b, &state) != nil {
				state = mirrorState{}
			}
		}
	}
	state.Active = m.safe(state.Active)
	if len(state.Active) == 0 {
		state.Active = m.allowed
	}
	if now.Before(state.Until) && state.Until.Sub(now) <= 6*time.Hour && len(state.Active) == 2 && state.Preferred == state.Active[1] {
		state.Active = []string{state.Active[1], state.Active[0]}
	}
	return state
}
func (state mirrorState) save(path string) {
	if path == "" {
		return
	}
	tmp, err := os.CreateTemp(filepath.Dir(path), ".mirrors-*")
	if err != nil {
		return
	}
	defer os.Remove(tmp.Name())
	err = json.NewEncoder(tmp).Encode(state)
	if tmp.Close() == nil && err == nil {
		_ = os.Rename(tmp.Name(), path)
	}
}

func (s site) searchPage(ctx context.Context, q Query, budget time.Duration) (site, []listing, error) {
	policy, ok := mirrors[s.name]
	if !ok || s.origin != policy.allowed[0] {
		rows, err := s.fetchListings(ctx, q)
		return s, rows, err
	}
	// Android launches a fresh process in the app's private cache directory per search.
	path := ""
	if runtime.GOOS == "android" {
		path = "vesper-mirrors-" + policy.id + ".json"
	}
	return s.withMirrors(ctx, q, budget, policy, path)
}
func (s site) fetchListings(ctx context.Context, q Query) ([]listing, error) {
	doc, err := s.page(ctx, s.searchURL(q))
	if err != nil {
		return nil, err
	}
	return s.listings(doc, q)
}

func (s site) withMirrors(ctx context.Context, q Query, budget time.Duration, m mirrorPolicy, path string) (site, []listing, error) {
	now := time.Now()
	state := m.load(path, now)
	var update chan []string
	if !now.Before(state.Refresh) || state.Refresh.Sub(now) > 24*time.Hour {
		update = make(chan []string, 1)
		go func() { update <- m.refresh(ctx) }()
	}
	dirty := false
	defer func() {
		if update != nil {
			select {
			case active := <-update:
				if len(active) > 0 {
					state.Active = active
					state.Refresh = now.Add(24 * time.Hour)
				} else {
					state.Refresh = now.Add(time.Hour)
				}
				dirty = true
			case <-ctx.Done():
				state.Refresh = now.Add(10 * time.Minute)
				dirty = true
			case <-time.After(75 * time.Millisecond):
				// Don't hold ready results until the registry request times out.
				state.Refresh = now.Add(10 * time.Minute)
				dirty = true
			}
		}
		if dirty {
			state.save(path)
		}
	}()
	var err error
	for i, origin := range state.Active {
		if ctx.Err() != nil {
			return s, nil, ctx.Err()
		}
		attempt := site{s.name, origin}
		limit := budget
		if i == 0 && len(state.Active) > 1 {
			limit = budget / 2
		}
		trial, cancel := context.WithTimeout(ctx, limit)
		var rows []listing
		rows, err = attempt.fetchListings(trial, q)
		cancel()
		if err == nil {
			if state.Preferred != origin || !now.Before(state.Until) {
				state.Preferred = origin
				state.Until = now.Add(6 * time.Hour)
				dirty = true
			}
			return attempt, rows, nil
		}
	}
	return s, nil, err
}
