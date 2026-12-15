package catalog

import (
	"context"
	"regexp"
	"slices"
	"strings"
	"time"
)

// A label is for display only. It never becomes a hostname or a download URL.
var trackerLabel = regexp.MustCompile(`^[a-zA-Z0-9][a-zA-Z0-9._-]{0,34}$`)

func (r release) source() string {
	names := strings.Split(r.Tracker, ",")
	if strings.TrimSpace(r.Tracker) == "" {
		names = []string{r.TrackerID}
	}
	for _, name := range names {
		name = strings.TrimSpace(name)
		p := provider(name)
		if p == "" && r.indexed && trackerLabel.MatchString(name) {
			p = "JacRed · " + name
		}
		if p == "" {
			continue
		}
		if r.TrackerID == "" || provider(r.TrackerID) == p || strings.EqualFold(name, r.TrackerID) ||
			r.indexed && trackerLabel.MatchString(r.TrackerID) && strings.HasPrefix(strings.ToLower(r.TrackerID), strings.ToLower(name)+".") {
			return p
		}
	}
	return ""
}

type lookup func(context.Context) ([]Result, error)
type Report struct {
	Completed int `json:"completed"`
	Total     int `json:"total"`
}

func Search(ctx context.Context, origin string, q Query) ([]Result, error) {
	rows, _, err := SearchAll(ctx, origin, q)
	return rows, err
}

func SearchAll(ctx context.Context, origin string, q Query) ([]Result, Report, error) {
	q.Title = strings.TrimSpace(q.Title)
	q.Original = strings.TrimSpace(q.Original)
	if _, err := address(origin, q); err != nil {
		return nil, Report{}, err
	}
	sources := []lookup{func(ctx context.Context) ([]Result, error) { return indexSearch(ctx, origin, q) }}
	// A private/custom index must not fan its queries out to public sites.
	if origin == defaultOrigin || origin == "" {
		if q.Anime && q.Year > 0 && (q.Shiki > 0 || q.Liberty > 0) {
			sources = append(sources, func(ctx context.Context) ([]Result, error) { return libertySearch(ctx, libertyAPI, q) })
		}
		if q.Anime && q.Year > 0 {
			sources = append(sources, func(ctx context.Context) ([]Result, error) {
				limited, cancel := context.WithTimeout(ctx, senuSearchTimeout)
				defer cancel()
				return senuSearch(limited, senuOrigin, q)
			})
		}
		for _, site := range sites {
			sources = append(sources, func(ctx context.Context) ([]Result, error) { return site.find(ctx, q) })
		}
		return collectSources(ctx, q, sources, 11*time.Second, len(sources)-len(sites), 850*time.Millisecond)
	}
	return combine(ctx, q, sources, 11*time.Second)
}

func combine(parent context.Context, q Query, sources []lookup, budget time.Duration) ([]Result, Report, error) {
	return collectSources(parent, q, sources, budget, 0, 0)
}

func collectSources(parent context.Context, q Query, sources []lookup, budget time.Duration, primary int, grace time.Duration) ([]Result, Report, error) {
	start := time.Now()
	ctx, cancel := context.WithTimeout(parent, budget)
	defer cancel()
	type response struct {
		index int
		rows  []Result
		err   error
	}
	replies := make(chan response, len(sources))
	for i, search := range sources {
		go func() { rows, err := search(ctx); replies <- response{i, rows, err} }()
	}
	var cutoff <-chan time.Time
	pending := primary
	active := 0
	status := Report{Total: len(sources)}
	seen := map[string]Result{}
collect:
	for range sources {
		select {
		case <-ctx.Done():
			break collect
		case <-cutoff:
			break collect
		case reply := <-replies:
			if reply.index < primary {
				pending--
				if reply.index == 0 && reply.err == nil {
					for _, row := range reply.rows {
						if row.Seeds > 0 && row.Audio != "" && row.Hash != "" && !row.noRussianAudio {
							active++
						}
					}
				}
				if pending == 0 && active >= 3 {
					cutoff = time.After(grace - time.Since(start))
				}
			}
			if reply.err != nil {
				continue
			}
			status.Completed++
			for _, row := range reply.rows {
				if row.noRussianAudio {
					seen[row.Hash] = row
					continue
				}
				if row.Hash == "" || row.Audio == "" {
					continue
				}
				previous, ok := seen[row.Hash]
				if !ok {
					seen[row.Hash] = row
					continue
				}
				// A contradicted soundtrack stays vetoed across every source.
				if previous.noRussianAudio {
					continue
				}
				best, other := previous, row
				if compare(row, previous, q.Chiq) < 0 {
					best, other = row, previous
				}
				// Real studio labels from another source win over SENU's synthetic
				// label. When only SENU names the studio, keep its label and
				// provider together on the better release, preserving its seeds
				// and video quality. Studios never move between other providers.
				if len(other.Studios) > 0 && (best.Provider == "SENU" && other.Provider != "SENU" ||
					other.Provider == "SENU" && len(best.Studios) == 0) {
					best.Provider = other.Provider
					best.Studios = slices.Clone(other.Studios)
				}
				seen[row.Hash] = best
			}
		}
	}
	if parent.Err() != nil {
		return nil, status, parent.Err()
	}
	if status.Completed == 0 {
		return nil, status, errCatalog
	}
	rows := make([]Result, 0, len(seen))
	for _, row := range seen {
		if !row.noRussianAudio {
			rows = append(rows, row)
		}
	}
	slices.SortFunc(rows, func(a, b Result) int { return compare(a, b, q.Chiq) })
	if len(rows) > 80 {
		rows = rows[:80]
	}
	return rows, status, nil
}
