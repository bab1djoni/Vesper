package catalog

import (
	"context"
	"encoding/json"
	"fmt"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

func frierenQuery() Query {
	return Query{Anime: true, Title: "Фрирен", Original: "Sousou no Frieren", Shiki: 52991, Year: 2023, Season: 1, Episode: 1}
}

func TestLibertyLookup(t *testing.T) {
	card := `"id":9542,"type":{"value":"TV"},"year":2023,"shikimori":{"id":52991},"is_blocked_by_geo":false,"is_blocked_by_copyrights":false`
	var searches atomic.Int32
	mock := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/app/search/releases":
			searches.Add(1)
			if r.URL.Query().Get("query") == "" {
				t.Error("empty search")
			}
			fmt.Fprintf(w, "[{%s}]", card)
		case "/anime/releases/9542":
			fmt.Fprintf(w, `{%s,"members":[{"role":{"value":"voicing"}}],"episodes":[{"ordinal":1,"release_id":9542}],"torrents":[{"description":"1-28","hash":"%s","quality":{"value":"1080p"},"codec":{"value":"x265/HEVC"},"seeders":15,"size":8200000000}]}`, card, strings.Repeat("a", 40))
		default:
			t.Error("unexpected request")
			http.Error(w, "bad", 404)
		}
	}))
	defer mock.Close()
	q := frierenQuery()
	for _, id := range []int{0, 9542} {
		q.Liberty = id
		rows, err := libertySearch(t.Context(), mock.URL, q)
		if err != nil || len(rows) != 1 {
			t.Fatal("missing release")
		}
		r := rows[0]
		if r.Provider != "AniLiberty" || strings.Join(r.Studios, "") != "AniLiberty" || r.Audio != "Русская озвучка" || r.Codec != "HEVC" || r.Height != 1080 || r.Seeds != 15 || r.Bytes != 8200000000 || r.LastEpisode != 28 {
			t.Fatal("metadata mismatch")
		}
		encoded, _ := json.Marshal(r)
		if strings.Contains(string(encoded), r.Hash) {
			t.Fatal("private release field leaked")
		}
	}
	if searches.Load() != 1 {
		t.Fatal("unnecessary repeat search")
	}
	for _, bad := range []Query{
		{Anime: true, Title: q.Title, Shiki: 3, Liberty: 9542, Year: 2023, Season: 1, Episode: 1},
		{Anime: true, Title: q.Title, Shiki: q.Shiki, Year: 2023},
		{Anime: true, Title: q.Title, Liberty: 9542, Year: 2023, Season: 1, Episode: 2},
		{Anime: true, Title: q.Title, Liberty: 9542, Year: 2022, Season: 1, Episode: 1},
	} {
		rows, _ := libertySearch(t.Context(), mock.URL, bad)
		if len(rows) > 0 {
			t.Fatal("accepted wrong release")
		}
	}
}

func TestLibertyVetoes(t *testing.T) {
	q := frierenQuery()
	var d libertyDetail
	if json.Unmarshal([]byte(`{"id":9542,"type":{"value":"TV"},"year":2023,"shikimori":{"id":52991},"is_blocked_by_geo":false,"is_blocked_by_copyrights":false,"members":[{"role":{"value":"voicing"}}],"episodes":[{"ordinal":1}]}`), &d) != nil {
		t.Fatal("fixture")
	}
	if !d.matches(q) {
		t.Fatal("identity rejected")
	}
	*d.Geo = true
	if d.matches(q) {
		t.Fatal("blocked by geo")
	}
	*d.Geo = false
	*d.Copyright = true
	if d.matches(q) {
		t.Fatal("blocked by copyright")
	}
	*d.Copyright = false
	hash := strings.Repeat("a", 40)
	d.Torrents = []libertyTorrent{
		{Hash: hash, Description: "2-28"}, {Hash: hash, Description: ""}, {Hash: "bad", Description: "1-28"},
		{Hash: hash, Description: "1-28", Magnet: "magnet:?xt=urn:btih:" + strings.Repeat("b", 40)},
		{Hash: hash, Description: "1-28", Release: &libertyCard{ID: 99}},
	}
	if len(d.results(q)) != 0 {
		t.Fatal("bad release metadata")
	}
	d.Torrents = []libertyTorrent{{Hash: hash, Description: "1-28"}}
	d.Members[0].Role.Value = "timing"
	if len(d.results(q)) != 0 {
		t.Fatal("unconfirmed soundtrack")
	}
}

func TestLibertySelection(t *testing.T) {
	q := frierenQuery()
	row := Result{FirstSeason: 1, LastSeason: 1, FirstEpisode: 1, LastEpisode: 28}
	for _, name := range []string{"Sousou no Frieren - 01.mkv", "[AniLiberty] Sousou no Frieren [01][1080p].mkv", "[01].mp4"} {
		i, err := Select([]string{"[02].mkv", name}, []int64{123, 456}, q, row)
		if err != nil || i != 1 {
			t.Errorf("failed %s", name)
		}
	}
	if _, err := Select([]string{"[01].mp4", "Sousou no Frieren - 01.mkv"}, []int64{123, 456}, q, row); err == nil {
		t.Fatal("ambiguous")
	}
	if _, err := Select([]string{"[01][02].mp4"}, []int64{123}, q, row); err == nil {
		t.Fatal("ambiguous number")
	}
}

func TestPartialEmptyCatalog(t *testing.T) {
	empty := func(context.Context) ([]Result, error) { return nil, nil }
	failed := func(context.Context) ([]Result, error) { return nil, errCatalog }
	rows, status, err := combine(t.Context(), frierenQuery(), []lookup{empty, failed}, time.Second)
	if err != nil || len(rows) != 0 || status.Completed != 1 || status.Total != 2 {
		t.Fatal("lost partial failure")
	}
}

func TestSavedLibertyResponses(t *testing.T) {
	dir := os.Getenv("VESPER_CATALOG_FIXTURES")
	if dir == "" {
		t.Skip("optional saved responses")
	}
	data, err := os.ReadFile(filepath.Join(dir, "libold477.json"))
	var choices []libertyCard
	if err != nil || json.Unmarshal(data, &choices) != nil {
		t.Fatal("invalid search response")
	}
	q := Query{Anime: true, Year: 2005, Shiki: 477, Season: 1, Episode: 1}
	hits := 0
	for _, choice := range choices {
		if choice.matches(q) {
			if choice.ID != 9651 {
				t.Fatal("wrong search hit")
			}
			hits++
		}
	}
	if hits != 1 {
		t.Fatal("expected one exact anime match")
	}
	for file, want := range map[string]int{"libdetail477.json": 2, "libdetail1.json": 3, "frieren.json": 2} {
		data, err := os.ReadFile(filepath.Join(dir, file))
		var detail libertyDetail
		if err != nil || json.Unmarshal(data, &detail) != nil {
			t.Fatal(file, "invalid response")
		}
		q := frierenQuery()
		q.Year = detail.Year
		q.Shiki = detail.Shikimori.ID
		if !detail.matches(q) || len(detail.results(q)) != want {
			t.Errorf("%s matched %d", file, len(detail.results(q)))
		}
	}
}
