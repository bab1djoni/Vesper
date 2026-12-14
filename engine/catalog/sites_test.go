package catalog

import (
	"context"
	"fmt"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"golang.org/x/text/encoding/charmap"
)

func TestIndexIncludesEveryLabeledRussianSource(t *testing.T) {
	mock := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		fmt.Fprint(w, `{"Results":[
  {"Tracker":"rutracker, rutor","Title":"Круг (2022) | RUS DUB","InfoHash":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"},
  {"Tracker":"kinozal","Title":"Круг (2022)","languages":["rus"],"InfoHash":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"},
  {"Tracker":"anidub","Title":"Круг (2022)","languages":["rus"],"InfoHash":"cccccccccccccccccccccccccccccccccccccccc"},
  {"Tracker":"nnmclub","Title":"Круг (2022) | RUS DUB","InfoHash":"dddddddddddddddddddddddddddddddddddddddd","ffprobe":[{"codec_type":"audio","tags":{"language":"ukr"}},{"codec_type":"subtitle","tags":{"language":"rus"}}]},
  {"Tracker":"unknown42","Title":"Круг (2022) | SUB RUS","InfoHash":"eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee","languages":["ukr"]},
  {"Tracker":"https://invalid.example","Title":"Круг (2022) | RUS DUB","InfoHash":"ffffffffffffffffffffffffffffffffffffffff"}
  ]}`)
	}))
	defer mock.Close()
	list, status, err := SearchAll(t.Context(), mock.URL, movie)
	if err != nil || status != (Report{1, 1}) || len(list) != 3 {
		t.Fatalf("expected 3 results from private index only, got %d %v %v", len(list), status, err)
	}
	labels := map[string]bool{}
	for _, r := range list {
		labels[r.Provider] = true
	}
	if !labels["JacRed · anidub"] || !labels["Кинозал"] || !labels["RuTracker.RU"] {
		t.Fatal("missing tracker")
	}
}

func TestSearchPages(t *testing.T) {
	for _, s := range sites {
		t.Run(s.name, func(t *testing.T) {
			var requests atomic.Int32
			mock := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
				requests.Add(1)
				encode := func(text string) {
					if s.name == "MegaPeer" {
						text, _ = charmap.Windows1251.NewEncoder().String(text)
					}
					fmt.Fprint(w, text)
				}
				const magnet = `<a href="magnet:?xt=urn:btih:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb&amp;tr=not-used">M</a>`
				if r.URL.Path == "/torrent/5/item" {
					encode(magnet + `<div id="descr">Аудио #1: Русский дубляж<br>Субтитры: English</div>`)
					return
				}
				if r.URL.Path == "/torrent/6/no" {
					encode(`<a href="magnet:?xt=urn:btih:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa">M</a><div id="descr">Audio: English<br>Субтитры: Русский</div><div>Audio: Russian</div>`)
					return
				}
				if s.origin+r.URL.RequestURI() != s.searchURL(movie) {
					t.Error("wrong endpoint")
				}
				name, source, count := "Круг (2022) 1080p", magnet, `<td><span class="green">&nbsp;8</span></td>`
				if s.name == "MegaPeer" {
					source = ""
					count = `<td><font color="#008000">8</font></td>`
					if r.URL.RawQuery != "search=%CA%F0%F3%E3" {
						t.Error("wrong encoding")
					}
				}
				if s.name == "The Pirate Bay" {
					name = "Circle.2022.1080p.RUS.DUB"
					count = `<td>8</td><td>11</td>`
				}
				encode(`<div id="index"><table><tr><td>` + source + `<a href="/torrent/5/item">` + name + `</a></td><td>1.5&nbsp;GiB</td>` + count + `</tr>
    <tr><td><a href="/torrent/6/no">Круг (2022) 720p</a></td></tr>
    <tr><td><a href="/torrent/7/year">Круг (2021) 720p</a></td></tr>
    <tr><td><a href="/torrent/8/other">Круг 2 (2022)</a></td></tr></table></div>`)
			}))
			defer mock.Close()
			s.origin = mock.URL
			results, err := s.find(t.Context(), movie)
			if err != nil || len(results) != 1 || requests.Load() > 3 {
				t.Fatalf("%d results %d HTTP requests %v", len(results), requests.Load(), err)
			}
			row := results[0]
			if row.Audio != "Русский дубляж" || row.Height != 1080 || row.Seeds != 8 || row.Bytes != 1536<<20 || row.Provider != s.name {
				t.Error("bad metadata")
			}
		})
	}
}

func TestDetailTargetsConfined(t *testing.T) {
	for _, s := range sites {
		if s.detailURL(s.origin+"/torrent/123/a-test") != s.origin+"/torrent/123/a-test" {
			t.Error("invalid exact origin")
		}
		for _, ref := range []string{"//host/torrent/2", "https://host/torrent/2", "/torrent/2/../x", "/torrent/2/%2E%2e", "/torrent/2?x=3", "/download/2", "magnet:?xt=bogus", "/torrent/2#tab"} {
			if s.detailURL(ref) != "" {
				t.Error("untrusted detail link")
			}
		}
	}
}

func TestPartialTimeoutDedupAndContradictoryAudio(t *testing.T) {
	source := func(rows ...Result) lookup { return func(context.Context) ([]Result, error) { return rows, nil } }
	a := Result{Hash: "a", Audio: "Русская озвучка", Seeds: 2}
	b := a
	b.Seeds = 5
	c := a
	c.Hash = "c"
	late := func(ctx context.Context) ([]Result, error) { <-ctx.Done(); return nil, ctx.Err() }
	bad := func(context.Context) ([]Result, error) { return nil, errFormat }
	list, status, err := combine(t.Context(), movie, []lookup{source(a, c), source(b, Result{Hash: "c", noRussianAudio: true}), bad, late}, 100*time.Millisecond)
	if err != nil || status != (Report{2, 4}) || len(list) != 1 || list[0].Seeds != 5 {
		t.Fatal("partial results or audio conflict")
	}
	if _, _, err := combine(t.Context(), movie, []lookup{bad}, time.Second); err == nil {
		t.Fatal("offline reported as no hits")
	}
}
func TestSeasonYearRequiresSeriesEvidence(t *testing.T) {
	row := release{Title: "Круг S02E03 (2024) RUS DUB", Tracker: "rutor", InfoHash: strings.Repeat("a", 40)}
	q := episode
	q.Season = 2
	if _, ok := row.match(q); ok {
		t.Fatal("unconfirmed year")
	}
	row.Info.Year = 2022
	if _, ok := row.match(q); !ok {
		t.Fatal("series premiere date ignored")
	}
	q.Episode = 4
	if _, ok := row.match(q); ok {
		t.Fatal("wrong episode")
	}
}
