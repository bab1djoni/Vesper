package catalog

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"net/http"
	"net/http/httptest"
	"regexp"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

var movie = Query{Title: "Круг", Original: "Circle", Year: 2022, Chiq: true}
var episode = Query{Title: "Круг", Original: "Circle", Year: 2022, Season: 1, Episode: 3, Chiq: true}

func TestJacRedCardAndOpaqueResults(t *testing.T) {
	var calls atomic.Int32
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		calls.Add(1)
		q := r.URL.Query()
		if r.Method != "GET" || r.URL.Path != "/api/v2.0/indexers/all/results" || q.Get("query") != "Circle" || q.Get("title") != "Круг" || q.Get("year") != "2022" || q.Get("title_original") != "Circle" || q.Get("is_serial") != "1" {
			t.Errorf("unexpected request %s", r.URL)
		}
		fmt.Fprint(w, `{"Results":[
  {"Tracker":"rutracker","TrackerId":"rutracker.org","Title":"Круг / Circle (2022) [AV1]","Size":21474836480.0,"Seeders":42,"MagnetUri":"magnet:?xt=urn:btih:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb&tr=http://invalid.local","ffprobe":[{"codec_type":"video","codec_name":"h264","height":1080},{"codec_type":"audio","tags":{"language":"rus","title":"Дубляж"}}]},
  {"TrackerId":"rutor.info","Title":"Круг (2022) 1080p AV1 | Русский дубляж","InfoHash":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA","Seeders":150},
  {"Tracker":"megapeer","Title":"Круг 720p HEVC","MagnetUri":"magnet:?xt=urn:btih:cccccccccccccccccccccccccccccccccccccccc","languages":["eng","rus"],"info":{"voices":["MVO"],"name":"Круг","relased":2022},"Seeders":22},
  {"Tracker":"rutor","Title":"Круг (2022) 1080p AVC | RUS DUB","InfoHash":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","Seeders":13},
  {"Tracker":"rutor","Title":"Круг (2022) 1080p AVC | RUS DUB","InfoHash":"dddddddddddddddddddddddddddddddddddddddd","Seeders":0},
  {"Tracker":"rutor","Title":"Круг (2022) | RUS DUB","Link":"https://invalid.local/download"},
  {"Tracker":"rutor","Title":"Круг (2022) | RUS DUB","Size":"malformed"}
  ]}`)
	}))
	defer server.Close()
	list, err := Search(t.Context(), server.URL, movie)
	if err != nil || len(list) != 4 {
		t.Fatalf("results %d, err %v", len(list), err)
	}
	if calls.Load() != 1 {
		t.Fatal("unexpected extra request")
	}
	if list[0].Provider != "RuTracker.RU" || list[0].Audio != "Русский дубляж" || list[0].Bytes != 20<<30 || list[0].Codec != "H.264" || list[0].Height != 1080 {
		t.Fatal("wrong media metadata")
	}
	if list[1].Provider != "MegaPeer" || list[1].Audio != "Русский многоголосый" || list[2].Codec != "AV1" || list[3].Seeds != 0 {
		t.Fatal("unexpected ranking")
	}
	for _, row := range list {
		if row.ID != ReleaseID(row.Hash, movie) || row.ID == ReleaseID(row.Hash, episode) || !regexp.MustCompile(`^local_[a-zA-Z0-9_-]{43}$`).MatchString(row.ID) {
			t.Fatal("unstable local ID")
		}
		payload, _ := json.Marshal(row)
		if strings.Contains(string(payload), row.Hash) || strings.Contains(string(payload), "magnet") || strings.Contains(string(payload), "Season") || strings.Contains(string(payload), "invalid.local") {
			t.Fatal("public response leak")
		}
	}
}

func TestRefusesRedirectAndCancels(t *testing.T) {
	var redirected atomic.Bool
	started := make(chan struct{})
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path == "/redirect" {
			redirected.Store(true)
			return
		}
		if r.URL.Query().Get("is_serial") == "2" {
			close(started)
			<-r.Context().Done()
			return
		}
		http.Redirect(w, r, "/redirect", 302)
	}))
	defer server.Close()
	if _, err := Search(t.Context(), server.URL, movie); err == nil || redirected.Load() || strings.Contains(err.Error(), server.URL) {
		t.Fatal("redirect followed or URL disclosed")
	}
	ctx, cancel := context.WithTimeout(t.Context(), time.Second)
	defer cancel()
	done := make(chan error, 1)
	go func() { _, err := Search(ctx, server.URL, episode); done <- err }()
	select {
	case <-started:
		cancel()
	case <-ctx.Done():
		t.Fatal("search not started")
	}
	if err := <-done; !errors.Is(err, context.Canceled) {
		t.Fatalf("cancel returned %v", err)
	}
}

func TestBoundedResults(t *testing.T) {
	for _, body := range []string{"[]", "{}}", `{"Results":null}`, `{"Results":"too bad"}`, `{"Results":[],"results":[]}`, `{"Results":[]}{}`, `{"Results":[{}`, `{"Results":[]}` + strings.Repeat(" ", maxResponse)} {
		if decode(t.Context(), strings.NewReader(body), func(release) {}) == nil {
			t.Errorf("accepted malformed reply, length %d", len(body))
		}
	}
	count := 0
	if err := decode(t.Context(), strings.NewReader(`{"jacred":true,"results":[{"Title":"one"},{"Seeders":"broken"},{"Title":"two"}],"extra":{"x":2}}`), func(release) { count++ }); err != nil || count != 2 {
		t.Errorf("got %d rows and %v", count, err)
	}
}

func TestStrictOriginAndQuery(t *testing.T) {
	if url, err := address("", movie); err != nil || !strings.HasPrefix(url, "https://jac.red/") {
		t.Fatal("wrong default")
	}
	for _, bad := range []string{"ftp://abc", "https://user:pass@example.org", "https://example.org?token=x", "https://example.org/#", "https://example.org/a", "https://example.org:0", "http:///"} {
		if _, err := address(bad, movie); err == nil {
			t.Errorf("accepted origin %s", bad)
		}
	}
	for _, bad := range []Query{{}, {Title: "Круг", Year: 1600}, {Title: "A", Season: 1}, {Title: "A", Episode: 2}} {
		if _, err := address("", bad); err == nil {
			t.Errorf("accepted query %+v", bad)
		}
	}
}

func TestAllowlistAndHash(t *testing.T) {
	r := release{Title: "Круг (2022) | Русский дубляж", InfoHash: strings.Repeat("a", 40)}
	for _, s := range []string{"rutor", "RuTracker.RU", "rutracker.org", "megapeer.vip"} {
		r.Tracker = s
		if _, ok := r.match(movie); !ok {
			t.Errorf("missing %s", s)
		}
	}
	for _, s := range []string{"", "rutor.example.com", "other", "rutracker.ru.example", "rutor.extra"} {
		r.Tracker = s
		if _, ok := r.match(movie); ok {
			t.Errorf("leaked provider %s", s)
		}
	}
	r.Tracker = "RuTor"
	r.TrackerID = "other"
	if _, ok := r.match(movie); ok {
		t.Fatal("conflicting tracker IDs")
	}
	r.MagnetURI = "magnet:?xt=urn:btih:" + strings.Repeat("b", 40)
	if r.hash() != "" {
		t.Fatal("conflicting hashes")
	}
}

func TestRussianAudio(t *testing.T) {
	for _, s := range []string{"RUS DUB", "Рус. официальный дубляж", "2xRus (DUB, MVO) + ENG | Sub Rus", "Звуковые дорожки: русский, английский | Субтитры: English", "Язык аудио #1: русский | Субтитры русские", "Audio 1: Russian (Dubbed) | Subs: Eng + Rus", "Многоголосый закадровый (RUS)", "RUS MVO | ENG SUB"} {
		if a := (release{Title: s}).russianAudio(); a == "" {
			t.Errorf("rejected %s", s)
		}
	}
	for _, s := range []string{"D, P, A, L1", "MVO | RUS SUB", "DUB RUS SUB", "Audio: ENG, RUS SUB", "Audio: English, Russian subtitles", "RUS + ENG", "DUB | RUS", "без русского дубляжа", "нет русской озвучки", "русская озвучка отсутствует", "русские субтитры", "RUS (не озвучка)", "русский постер H264 AC3 ENG"} {
		if a := (release{Title: s}).russianAudio(); a != "" {
			t.Errorf("unexpected audio %s for %s", a, s)
		}
	}
	for _, fixture := range []string{
		`{"Title":"RUS DUB","languages":["eng"]}`,
		`{"Title":"Без аудио: RUS"}`,
		`{"Title":"RUS DUB","languages":["rus"],"ffprobe":[{"codec_type":"audio","tags":{"language":"eng"}},{"codec_type":"subtitle","tags":{"language":"rus"}}]}`,
		`{"languages":["rus"], "ffprobe":[{"codec_type":"subtitle","tags":{"language":"rus"}}]}`,
		`{"ffprobe":[{"codec_type":"audio","tags":{"language":"rus","title":"комментарий режиссера"}}]}`,
	} {
		var row release
		if json.Unmarshal([]byte(fixture), &row) != nil || row.russianAudio() != "" {
			t.Fatal("non-Russian or commentary-only audio accepted")
		}
	}
}

func TestTitlesAndEpisodes(t *testing.T) {
	for _, s := range []string{"Круг 2 (2022)", "Круглый (2022)", "Круг (2021)", "Круг", "Круг S01E03 (2022)", "Круг (Сезон 1) (2022)", "Круг (2021) [релиз 2022]"} {
		if _, ok := (release{Title: s}).matchesTitle(movie); ok {
			t.Errorf("wrong movie %s", s)
		}
	}
	for _, s := range []string{"Круг S01E03", "Круг 1x03", "Круг [Сезон 1, серии 1-10]", "Круг (1 сезон, 3 серия)", "Circle [S1E1-10]", "Круг [S01]"} {
		if _, ok := (release{Title: s + " (2022)"}).matchesTitle(episode); !ok {
			t.Errorf("rejected %s", s)
		}
	}
	for _, s := range []string{"Круг S01E30", "Круг S02E03", "Круг", "Круг (1 сезон, 5 серия)", "Круг Сезон 1, серии 4-10", "Круг S1E1-2"} {
		if _, ok := (release{Title: s + " (2022)"}).matchesTitle(episode); ok {
			t.Errorf("wrong episode %s", s)
		}
	}
}

func TestEpisodeInMetadata(t *testing.T) {
	row := release{Title: "Круг E04 (2022)"}
	row.Info.Seasons = []int{1}
	if _, ok := row.matchesTitle(episode); ok {
		t.Error("wrong episode in a matched season")
	}
	row.Title = "Круг (2022) сезон 1 серия 3"
	row.Info.Seasons = nil
	if _, ok := row.matchesTitle(episode); !ok {
		t.Error("year mistaken for season")
	}
}

func TestSelect(t *testing.T) {
	for _, tc := range []struct {
		query Query
		paths []string
		want  int
	}{
		{movie, []string{"sample.mp4", "film.mkv", "trailer.avi"}, 1},
		{movie, []string{"a.mp4", "b.mp4"}, -1},
		{movie, []string{"S01E03.mp4"}, -1},
		{episode, []string{"S02/S01E03.mp4"}, -1},
		{episode, []string{"video.S01E04.mkv", "video.S01E03.mp4", "video.S03E03.mp4"}, 1},
		{episode, []string{"03.mp4", "01.mp4"}, 0},
		{episode, []string{"S02/03.mp4", "S01/03.mkv"}, 1},
		{episode, []string{"03.mp4", "S01E03.mkv"}, -1},
		{episode, []string{"04.mp4"}, -1},
		{episode, []string{"S01E03-04.mp4"}, -1},
	} {
		sizes := make([]int64, len(tc.paths))
		for i := range sizes {
			sizes[i] = 1 << 34
		}
		got, err := Select(tc.paths, sizes, tc.query, Result{FirstSeason: 1, LastSeason: 1})
		if got != tc.want || (err != nil) != (tc.want == -1) {
			t.Errorf("for %v got %d want %d", tc.paths, got, tc.want)
		}
	}
}
