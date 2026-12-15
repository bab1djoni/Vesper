package catalog

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"html"
	"net/http"
	"net/http/httptest"
	"os"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"github.com/anacrolix/torrent/bencode"
	"github.com/anacrolix/torrent/metainfo"
)

type senuTestIndexEntry struct {
	Title     string `json:"title"`
	Content   string `json:"content"`
	Date      string `json:"date"`
	Permalink string `json:"permalink"`
}

func senuIndexJSON(entries ...senuTestIndexEntry) string {
	data, _ := json.Marshal(entries)
	return string(data)
}

type senuTestTorrentLink struct {
	href  string
	label string
	meta  string
}

func senuTestPage(title, subtitle, typ, dates, voices, alt, note string, torrents ...senuTestTorrentLink) string {
	var fields strings.Builder
	fields.WriteString("<ul>")
	if alt != "" {
		fmt.Fprintf(&fields, "<li><strong>Альтернативные названия</strong>: <code>%s</code></li>", html.EscapeString(alt))
	}
	if typ != "" {
		fmt.Fprintf(&fields, "<li><strong>Тип</strong>: <code>%s</code></li>", html.EscapeString(typ))
	}
	if dates != "" {
		fmt.Fprintf(&fields, "<li><strong>Даты выпуска</strong>: <code>%s</code></li>", html.EscapeString(dates))
	}
	if voices != "" {
		fmt.Fprintf(&fields, "<li><strong>Роли озвучивали</strong>: <code>%s</code></li>", html.EscapeString(voices))
	}
	fields.WriteString("</ul>")
	var links strings.Builder
	if len(torrents) > 0 {
		links.WriteString("<h4>Скачать torrent</h4><ul>")
		for _, item := range torrents {
			fmt.Fprintf(&links, `<li><a class=link href="%s">%s</a> <strong>%s</strong></li>`,
				html.EscapeString(item.href), html.EscapeString(item.label), html.EscapeString(item.meta))
		}
		links.WriteString("</ul>")
	}
	return fmt.Sprintf(`<!doctype html><html lang="ru"><head><meta charset="utf-8"><title>%s - SENU</title></head><body>
<article class="has-image main-article"><header class="article-header"><div class="article-title-wrapper">
<h2 class="article-title"><a href=/p/1/>%s</a></h2><h3 class="article-subtitle">%s</h3></div>
<footer class="article-time"><div><time class="article-time--published">%s</time></div></footer></header>
<section class="article-content">%s%s%s</section></article></body></html>`,
		html.EscapeString(title), html.EscapeString(title), html.EscapeString(subtitle), html.EscapeString(dates), note, fields.String(), links.String())
}

type senuTestTorrentSpec struct {
	single       string
	dir          string
	names        []string
	sizes        []int64
	private      bool
	announce     string
	announceList [][]string
	webSeeds     []string
}

func senuTestTorrent(t *testing.T, spec senuTestTorrentSpec) ([]byte, string) {
	t.Helper()
	if len(spec.sizes) == 0 {
		t.Fatal("empty torrent fixture")
	}
	info := metainfo.Info{PieceLength: 16 << 20, Pieces: make([]byte, 20)}
	if spec.dir != "" {
		info.Name = spec.dir
		if len(spec.names) != len(spec.sizes) {
			t.Fatal("bad torrent fixture")
		}
		for i, name := range spec.names {
			info.Files = append(info.Files, metainfo.FileInfo{Length: spec.sizes[i], Path: strings.Split(name, "/")})
		}
	} else {
		info.Name = spec.single
		info.Length = spec.sizes[0]
	}
	if spec.private {
		flag := true
		info.Private = &flag
	}
	encoded, err := bencode.Marshal(info)
	if err != nil {
		t.Fatal(err)
	}
	meta := metainfo.MetaInfo{
		InfoBytes:    encoded,
		Announce:     spec.announce,
		AnnounceList: metainfo.AnnounceList(spec.announceList),
		UrlList:      metainfo.UrlList(spec.webSeeds),
	}
	var buf bytes.Buffer
	if err := meta.Write(&buf); err != nil {
		t.Fatal(err)
	}
	return buf.Bytes(), meta.HashInfoBytes().HexString()
}

func senuResetCache(t *testing.T) {
	t.Helper()
	senuIndexes.mu.Lock()
	oldEntries := senuIndexes.entries
	oldNow := senuIndexes.now
	oldTTL := senuIndexes.ttl
	senuIndexes.entries = make(map[string]senuCachedIndex)
	senuIndexes.now = time.Now
	senuIndexes.ttl = senuIndexTTL
	senuIndexes.mu.Unlock()
	t.Cleanup(func() {
		senuIndexes.mu.Lock()
		senuIndexes.entries = oldEntries
		senuIndexes.now = oldNow
		senuIndexes.ttl = oldTTL
		senuIndexes.mu.Unlock()
	})
}

var senuChainsawFiles = []struct {
	name string
	size int64
}{
	{"Chainsaw_Man_-_[01]_[Absurd_&_Amutyan]_[10bit]_[AAC].mkv", 1427764801},
	{"Chainsaw_Man_-_[02]_[Absurd_&_Amutyan]_[10bit]_[AAC].mkv", 1516810508},
	{"Chainsaw_Man_-_[03]_[Absurd_&_Amutyan]_[8bit]_[AAC].mkv", 1474603452},
	{"Chainsaw_Man_-_[04]_[Absurd_&_Amutyan]_[8bit]_[AAC].mkv", 1469555645},
	{"Chainsaw_Man_-_[05]_[Absurd_&_Amutyan]_[8bit]_[AAC].mkv", 1471166654},
	{"Chainsaw_Man_-_[06]_[Absurd_&_Amutyan]_[8bit]_[AAC].mkv", 1471967265},
	{"Chainsaw_Man_-_[07]_[Absurd_&_Amutyan]_[8bit]_[AAC].mkv", 1470103676},
	{"Chainsaw_Man_-_[08]_[Absurd_&_Amutyan]_[8bit]_[AAC].mkv", 1473938016},
	{"Chainsaw_Man_-_[09]_[Absurd_&_Amutyan]_[8bit]_[AAC].mkv", 1466967535},
	{"Chainsaw_Man_-_[10]_[Absurd_&_Amutyan]_[8bit]_[AAC].mkv", 1568021825},
	{"Chainsaw_Man_-_[11]_[Absurd_&_Amutyan]_[8bit]_[AAC].mkv", 1469843128},
	{"Chainsaw_Man_-_[12]_[Absurd_&_Amutyan]_[8bit]_[AAC].mkv", 1469203396},
}

func senuChainsawPathsSizes() ([]string, []int64) {
	names := make([]string, len(senuChainsawFiles))
	sizes := make([]int64, len(senuChainsawFiles))
	for i, file := range senuChainsawFiles {
		names[i] = file.name
		sizes[i] = file.size
	}
	return names, sizes
}

const senuYourNameFile = "Kim_ no_Na_wa_[Onibaku_&_Ko]_[BDRip_720p_10bit]_[Vorbis].mkv"
const senuYourNameSize = int64(3650598443)

func TestSenuSearchMatchesPageAndSelect(t *testing.T) {
	senuResetCache(t)
	seriesNames, seriesSizes := senuChainsawPathsSizes()
	seriesData, seriesHash := senuTestTorrent(t, senuTestTorrentSpec{
		dir: "Chainsaw Man", names: seriesNames, sizes: seriesSizes,
		announce:     "https://tracker.invalid/announce",
		announceList: [][]string{{"https://tracker.invalid/announce"}, {"udp://tracker.invalid:80/announce"}},
		webSeeds:     []string{"http://seed.invalid/file"},
	})
	movieData, movieHash := senuTestTorrent(t, senuTestTorrentSpec{
		single: senuYourNameFile, sizes: []int64{senuYourNameSize},
		announce: "http://tracker.onibaku.invalid/announce",
	})

	var mock *httptest.Server
	var indexCalls, page1643, page1579, page1649 atomic.Int32
	var torrent1748, torrent1579, torrent1806 atomic.Int32
	mock = httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodGet {
			t.Errorf("unexpected method %s", r.Method)
			http.Error(w, "method", http.StatusMethodNotAllowed)
			return
		}
		switch r.URL.Path {
		case "/search/index.json":
			indexCalls.Add(1)
			fmt.Fprint(w, senuIndexJSON(
				senuTestIndexEntry{Title: "Человек-бензопила", Content: "Chainsaw Man\nДэндзи — простой подросток&hellip;\nAmutyan, Absurd, Сафа", Date: "2022-10-12T00:00:00Z", Permalink: mock.URL + "/p/1643/"},
				senuTestIndexEntry{Title: "Твоё имя", Content: "Your Name\nВ размеренном спокойствии&hellip;\nEladiel, Zendos, Absurd", Date: "2016-07-03T00:00:00Z", Permalink: mock.URL + "/p/1579/"},
				senuTestIndexEntry{Title: "Перерождение безработного 2", Content: "Mushoku Tensei II: Isekai Ittara Honki Dasu\nГлавный герой&hellip;\nСафа, crabsta", Date: "2023-07-10T00:00:00Z", Permalink: mock.URL + "/p/1649/"},
			))
		case "/p/1643/":
			page1643.Add(1)
			fmt.Fprint(w, senuTestPage("Человек-бензопила", "Chainsaw Man", "Сериал, 12 эп., ~24 мин.", "с 12.10.2022", "Amutyan, Absurd", "", "",
				senuTestTorrentLink{href: "/media/1748.torrent", label: "Chainsaw Man", meta: "[AVC 1080p, 12 файл(ов), 16.5 GiB]"}))
		case "/media/1748.torrent":
			torrent1748.Add(1)
			_, _ = w.Write(seriesData)
		case "/p/1579/":
			page1579.Add(1)
			fmt.Fprint(w, senuTestPage("Твоё имя", "Your Name", "Фильм, 1", "03.07.2016", "Eladiel, Zendos, Absurd, Shoker, LiaNdrY", "", "",
				senuTestTorrentLink{href: "/media/1579.torrent", label: "Your Name", meta: "[BDRip 720p, 1 файл(ов), 3.40 GiB]"}))
		case "/media/1579.torrent":
			torrent1579.Add(1)
			_, _ = w.Write(movieData)
		case "/p/1649/":
			page1649.Add(1)
			fmt.Fprint(w, senuTestPage("Перерождение безработного 2", "Mushoku Tensei II: Isekai Ittara Honki Dasu",
				"Сериал, 12 эп. + OVA + 12 эп., ~24 мин.", "с 10.07.2023 по 25.09.2023, с 08.04.2024 по 01.07.2024", "", "",
				"<p><em><strong>Релиз содержит только переведённые субтитры, без озвучки</strong></em></p>",
				senuTestTorrentLink{href: "/media/1806.torrent", label: "Mushoku Tensei 2", meta: "[BD HEVC 1080p, 25 файл(ов), 27.8 GiB]"}))
		case "/media/1806.torrent":
			torrent1806.Add(1)
			_, _ = w.Write(seriesData)
		default:
			http.NotFound(w, r)
		}
	}))
	defer mock.Close()

	episode := Query{Anime: true, Title: "Человек-бензопила", Original: "Chainsaw Man", Year: 2022, Season: 1, Episode: 2}
	rows, err := senuSearch(t.Context(), mock.URL, episode)
	if err != nil || len(rows) != 1 {
		t.Fatalf("episode rows %d, err %v", len(rows), err)
	}
	row := rows[0]
	if row.Provider != "SENU" || strings.Join(row.Studios, "") != "SENU" || row.Audio != "Русская озвучка" ||
		row.Height != 1080 || row.Codec != "H.264" || row.Seeds != -1 || row.Bytes <= 0 ||
		row.Hash != seriesHash || row.ID != ReleaseID(seriesHash, episode) || row.Title != episode.Title ||
		row.FirstSeason != 1 || row.LastSeason != 1 || row.FirstEpisode != 1 || row.LastEpisode != 12 {
		t.Fatalf("bad metadata: %+v", row)
	}
	payload, _ := json.Marshal(row)
	for _, leak := range []string{seriesHash, "tracker.invalid", "seed.invalid", "magnet", ".mkv"} {
		if strings.Contains(string(payload), leak) {
			t.Fatalf("leaked %q in result JSON %s", leak, payload)
		}
	}
	episodeIndex, err := Select(seriesNames, seriesSizes, episode, row)
	if err != nil || episodeIndex != 1 || !strings.Contains(seriesNames[episodeIndex], "[02]") {
		t.Fatalf("Select episode 2 = %d, %v", episodeIndex, err)
	}

	movie := Query{Anime: true, Title: "Твоё имя", Original: "Your Name", Year: 2016}
	movieRows, err := senuSearch(t.Context(), mock.URL, movie)
	if err != nil || len(movieRows) != 1 {
		t.Fatalf("movie rows %d, err %v", len(movieRows), err)
	}
	movieRow := movieRows[0]
	if movieRow.Provider != "SENU" || strings.Join(movieRow.Studios, "") != "SENU" || movieRow.Audio != "Русская озвучка" ||
		movieRow.Height != 720 || movieRow.Codec != "" || movieRow.Bytes != senuYourNameSize ||
		movieRow.Hash != movieHash || movieRow.ID != ReleaseID(movieHash, movie) ||
		movieRow.FirstSeason != 0 || movieRow.LastSeason != 0 || movieRow.FirstEpisode != 0 || movieRow.LastEpisode != 0 {
		t.Fatalf("bad movie metadata: %+v", movieRow)
	}
	movieIndex, err := Select([]string{senuYourNameFile}, []int64{senuYourNameSize}, movie, movieRow)
	if err != nil || movieIndex != 0 {
		t.Fatalf("Select movie = %d, %v", movieIndex, err)
	}
	if indexCalls.Load() != 1 {
		t.Fatalf("index fetched %d times", indexCalls.Load())
	}

	subtitlesOnly := Query{Anime: true, Title: "Перерождение безработного 2", Original: "Mushoku Tensei II: Isekai Ittara Honki Dasu", Year: 2023, Season: 1, Episode: 1}
	rows, err = senuSearch(t.Context(), mock.URL, subtitlesOnly)
	if err != nil || len(rows) != 0 || page1649.Load() != 1 || torrent1806.Load() != 0 {
		t.Fatalf("subtitles-only accepted: rows %d err %v page %d torrent %d", len(rows), err, page1649.Load(), torrent1806.Load())
	}
	before := page1643.Load()
	wrongTitle := episode
	wrongTitle.Title = "Человек"
	wrongTitle.Original = "Chainsaw"
	if rows, err = senuSearch(t.Context(), mock.URL, wrongTitle); err != nil || len(rows) != 0 || page1643.Load() != before {
		t.Fatalf("wrong title accepted: rows %d err %v", len(rows), err)
	}
	if indexCalls.Load() != 1 {
		t.Fatalf("index cache missed: %d", indexCalls.Load())
	}
	if page1643.Load() == 0 || page1579.Load() == 0 || torrent1748.Load() == 0 || torrent1579.Load() == 0 {
		t.Fatal("missing fixture requests")
	}
}

func TestSenuStrictPageChecksAndSeasonMarker(t *testing.T) {
	senuResetCache(t)
	seriesNames, seriesSizes := senuChainsawPathsSizes()
	seriesData, _ := senuTestTorrent(t, senuTestTorrentSpec{dir: "Chainsaw Man", names: seriesNames, sizes: seriesSizes})
	movieData, _ := senuTestTorrent(t, senuTestTorrentSpec{single: senuYourNameFile, sizes: []int64{senuYourNameSize}})
	seasonFile := "Dr. Stone S02E01.mkv"
	seasonSize := int64(123456789)
	seasonData, _ := senuTestTorrent(t, senuTestTorrentSpec{single: seasonFile, sizes: []int64{seasonSize}})

	var mock *httptest.Server
	var media1748, media1579, media1707 atomic.Int32
	mock = httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/search/index.json":
			fmt.Fprint(w, senuIndexJSON(
				senuTestIndexEntry{Title: "Человек-бензопила", Content: "Chainsaw Man\nОписание\nAmutyan, Absurd", Date: "2022-10-12T00:00:00Z", Permalink: mock.URL + "/p/1643/"},
				senuTestIndexEntry{Title: "Твоё имя", Content: "Your Name\nОписание\nEladiel, Zendos", Date: "2016-07-03T00:00:00Z", Permalink: mock.URL + "/p/1579/"},
				senuTestIndexEntry{Title: "Доктор Стоун: Каменные войны [ТВ-2]", Content: "Dr. Stone: Stone Wars\nОписание\nAbsurd, Lissa", Date: "2021-01-14T00:00:00Z", Permalink: mock.URL + "/p/1635/"},
			))
		case "/p/1643/":
			fmt.Fprint(w, senuTestPage("Человек-бензопила", "Chainsaw Man", "Сериал, 12 эп., ~24 мин.", "с 12.10.2022", "Amutyan, Absurd", "", "",
				senuTestTorrentLink{href: "/media/1748.torrent", label: "Chainsaw Man", meta: "[AVC 1080p, 12 файл(ов), 16.5 GiB]"}))
		case "/media/1748.torrent":
			media1748.Add(1)
			_, _ = w.Write(seriesData)
		case "/p/1579/":
			fmt.Fprint(w, senuTestPage("Твоё имя", "Your Name", "Фильм, 1", "03.07.2016", "Eladiel, Zendos, Absurd", "", "",
				senuTestTorrentLink{href: "/media/1579.torrent", label: "Your Name", meta: "[BDRip 720p, 1 файл(ов), 3.40 GiB]"}))
		case "/media/1579.torrent":
			media1579.Add(1)
			_, _ = w.Write(movieData)
		case "/p/1635/":
			fmt.Fprint(w, senuTestPage("Доктор Стоун: Каменные войны [ТВ-2]", "Dr. Stone: Stone Wars", "Сериал, 11 эп., ~24 мин.", "с 14.01.2021 по 25.05.2021", "Absurd, Lissa", "", "",
				senuTestTorrentLink{href: "/media/1707.torrent", label: "Dr. Stone: Stone Wars", meta: "[BDRip 720p, 11 файл(ов), 7.9 GiB]"}))
		case "/media/1707.torrent":
			media1707.Add(1)
			_, _ = w.Write(seasonData)
		default:
			http.NotFound(w, r)
		}
	}))
	defer mock.Close()

	badQueries := []Query{
		{Anime: true, Title: "Человек-бензопила", Original: "Chainsaw Man", Year: 2021, Season: 1, Episode: 2},
		{Anime: true, Title: "Человек-бензопила", Original: "Chainsaw Man", Year: 2022, Season: 2, Episode: 2},
		{Anime: true, Title: "Человек-бензопила", Original: "Chainsaw Man", Year: 2022},
		{Anime: true, Title: "Человек-бензопила", Original: "Chainsaw Man", Year: 2022, Season: 1, Episode: 13},
		{Anime: true, Title: "Человек-бензопила", Original: "Chainsaw Man 2", Year: 2022, Season: 1, Episode: 2},
		{Anime: true, Title: "Человек-бензопила 2", Original: "Chainsaw Man 2", Year: 2022, Season: 1, Episode: 2},
		{Anime: true, Title: "Твоё имя", Original: "Your Name", Year: 2016, Season: 1, Episode: 1},
		{Anime: true, Title: "Твоё имя", Original: "Your Name", Year: 2015},
		{Anime: true, Title: "Доктор Стоун: Каменные войны", Original: "Dr. Stone: Stone Wars", Year: 2021, Season: 1, Episode: 1},
	}
	for i, query := range badQueries {
		rows, err := senuSearch(t.Context(), mock.URL, query)
		if err != nil || len(rows) != 0 {
			t.Fatalf("negative query %d accepted: rows %d err %v", i, len(rows), err)
		}
	}
	if media1748.Load() != 0 || media1579.Load() != 0 || media1707.Load() != 0 {
		t.Fatalf("torrents fetched for rejected pages: %d %d %d", media1748.Load(), media1579.Load(), media1707.Load())
	}

	season := Query{Anime: true, Title: "Доктор Стоун: Каменные войны", Original: "Dr. Stone: Stone Wars", Year: 2021, Season: 2, Episode: 1}
	rows, err := senuSearch(t.Context(), mock.URL, season)
	if err != nil || len(rows) != 1 || media1707.Load() != 1 {
		t.Fatalf("season marker rows %d err %v torrents %d", len(rows), err, media1707.Load())
	}
	row := rows[0]
	if row.FirstSeason != 2 || row.LastSeason != 2 || row.FirstEpisode != 1 || row.LastEpisode != 11 || row.Height != 720 {
		t.Fatalf("bad season metadata: %+v", row)
	}
	if index, err := Select([]string{seasonFile}, []int64{seasonSize}, season, row); err != nil || index != 0 {
		t.Fatalf("Select season = %d, %v", index, err)
	}
}

func TestSenuPrefers1080p(t *testing.T) {
	senuResetCache(t)
	lowData, _ := senuTestTorrent(t, senuTestTorrentSpec{single: "Quality 720.mkv", sizes: []int64{1000}})
	highData, _ := senuTestTorrent(t, senuTestTorrentSpec{single: "Quality 1080.mkv", sizes: []int64{2000}})
	var mock *httptest.Server
	mock = httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/search/index.json":
			fmt.Fprint(w, senuIndexJSON(senuTestIndexEntry{Title: "Качество", Content: "Quality\nОписание\nAbsurd", Date: "2020-01-01T00:00:00Z", Permalink: mock.URL + "/p/1001/"}))
		case "/p/1001/":
			fmt.Fprint(w, senuTestPage("Качество", "Quality", "Фильм, 1", "01.01.2020", "Absurd", "", "",
				senuTestTorrentLink{href: "/media/1.torrent", label: "Quality 720", meta: "[BDRip 720p, 1 файл(ов), 1 GiB]"},
				senuTestTorrentLink{href: "/media/2.torrent", label: "Quality 1080", meta: "[AVC 1080p, 1 файл(ов), 2 GiB]"}))
		case "/media/1.torrent":
			_, _ = w.Write(lowData)
		case "/media/2.torrent":
			_, _ = w.Write(highData)
		default:
			http.NotFound(w, r)
		}
	}))
	defer mock.Close()
	q := Query{Anime: true, Title: "Качество", Original: "Quality", Year: 2020}
	rows, err := senuSearch(t.Context(), mock.URL, q)
	if err != nil || len(rows) != 2 || rows[0].Height != 1080 || rows[0].Codec != "H.264" || rows[1].Height != 720 {
		t.Fatalf("1080p priority failed: %+v, err %v", rows, err)
	}
}

func TestSenuTorrentMetadata(t *testing.T) {
	data, hash := senuTestTorrent(t, senuTestTorrentSpec{
		dir: "Release", names: []string{"folder/movie.mkv", "extra/readme.txt"}, sizes: []int64{1234, 56},
		announce:     "https://tracker.invalid/announce",
		announceList: [][]string{{"https://tracker.invalid/announce"}, {"udp://tracker2.invalid:80/announce"}},
		webSeeds:     []string{"http://seed.invalid/movie"},
	})
	torrent, err := senuParseTorrent(data)
	if err != nil || torrent.Hash != hash || torrent.Bytes != 1290 || len(torrent.Paths) != 2 ||
		torrent.Paths[0] != "folder/movie.mkv" || torrent.Paths[1] != "extra/readme.txt" ||
		torrent.Sizes[0] != 1234 || torrent.Sizes[1] != 56 {
		t.Fatalf("bad metadata: %+v err %v", torrent, err)
	}
	dump := fmt.Sprintf("%#v", torrent)
	for _, tracker := range []string{"tracker.invalid", "tracker2.invalid", "seed.invalid", "announce"} {
		if strings.Contains(dump, tracker) {
			t.Fatalf("tracker retained: %s", dump)
		}
	}
	privateData, _ := senuTestTorrent(t, senuTestTorrentSpec{single: "private.mkv", sizes: []int64{100}, private: true})
	if _, err := senuParseTorrent(privateData); !errors.Is(err, errSenuPrivate) {
		t.Fatalf("private torrent accepted: %v", err)
	}
	unsafeData, _ := senuTestTorrent(t, senuTestTorrentSpec{dir: "Bad", names: []string{"../evil.mkv"}, sizes: []int64{100}})
	for _, bad := range [][]byte{nil, []byte("not a torrent"), unsafeData} {
		if _, err := senuParseTorrent(bad); !errors.Is(err, errFormat) {
			t.Fatalf("malformed torrent accepted: %v", err)
		}
	}
}

func TestSenuTorrentSecurity(t *testing.T) {
	senuResetCache(t)
	var evilCalls atomic.Int32
	evil := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		evilCalls.Add(1)
		http.Error(w, "stolen", http.StatusBadRequest)
	}))
	defer evil.Close()
	evilHost := strings.TrimPrefix(evil.URL, "http://")

	privateData, _ := senuTestTorrent(t, senuTestTorrentSpec{single: "private.mkv", sizes: []int64{100}, private: true})
	var mock *httptest.Server
	var media9001, media9003, unexpected atomic.Int32
	mock = httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/search/index.json":
			fmt.Fprint(w, senuIndexJSON(
				senuTestIndexEntry{Title: "Приватный фильм", Content: "Private Movie\nОписание\nAbsurd", Date: "2020-01-01T00:00:00Z", Permalink: mock.URL + "/p/1001/"},
				senuTestIndexEntry{Title: "Внешние ссылки", Content: "External Links\nОписание\nAbsurd", Date: "2020-01-01T00:00:00Z", Permalink: mock.URL + "/p/1002/"},
				senuTestIndexEntry{Title: "Редирект торрента", Content: "Redirect Torrent\nОписание\nAbsurd", Date: "2020-01-01T00:00:00Z", Permalink: mock.URL + "/p/1003/"},
				senuTestIndexEntry{Title: "Редирект страницы", Content: "Redirect Page\nОписание\nAbsurd", Date: "2020-01-01T00:00:00Z", Permalink: mock.URL + "/p/1004/"},
			))
		case "/p/1001/":
			fmt.Fprint(w, senuTestPage("Приватный фильм", "Private Movie", "Фильм, 1", "01.01.2020", "Absurd", "", "",
				senuTestTorrentLink{href: "/media/9001.torrent", label: "Private", meta: "[BDRip 1080p, 1 файл(ов), 1 GiB]"}))
		case "/media/9001.torrent":
			media9001.Add(1)
			_, _ = w.Write(privateData)
		case "/p/1002/":
			fmt.Fprint(w, senuTestPage("Внешние ссылки", "External Links", "Фильм, 1", "01.01.2020", "Absurd", "", "",
				senuTestTorrentLink{href: evil.URL + "/media/1.torrent", label: "Evil", meta: "[BDRip 1080p, 1 файл(ов), 1 GiB]"},
				senuTestTorrentLink{href: "//" + evilHost + "/media/2.torrent", label: "Evil2", meta: "[BDRip 1080p, 1 файл(ов), 1 GiB]"},
				senuTestTorrentLink{href: "/media/1.torrent?x=1", label: "Query", meta: "[BDRip 1080p, 1 файл(ов), 1 GiB]"},
				senuTestTorrentLink{href: "/media/../x.torrent", label: "Traversal", meta: "[BDRip 1080p, 1 файл(ов), 1 GiB]"},
				senuTestTorrentLink{href: "magnet:?xt=urn:btih:" + strings.Repeat("a", 40), label: "Magnet", meta: "[BDRip 1080p, 1 файл(ов), 1 GiB]"}))
		case "/p/1003/":
			fmt.Fprint(w, senuTestPage("Редирект торрента", "Redirect Torrent", "Фильм, 1", "01.01.2020", "Absurd", "", "",
				senuTestTorrentLink{href: "/media/9003.torrent", label: "Redirect", meta: "[BDRip 1080p, 1 файл(ов), 1 GiB]"}))
		case "/media/9003.torrent":
			media9003.Add(1)
			http.Redirect(w, r, evil.URL+"/stolen.torrent", http.StatusFound)
		case "/p/1004/":
			http.Redirect(w, r, evil.URL+"/stolen-page", http.StatusFound)
		default:
			unexpected.Add(1)
			http.NotFound(w, r)
		}
	}))
	defer mock.Close()

	for i, tc := range []struct {
		query   Query
		wantErr bool
	}{
		{Query{Anime: true, Title: "Приватный фильм", Original: "Private Movie", Year: 2020}, false},
		{Query{Anime: true, Title: "Внешние ссылки", Original: "External Links", Year: 2020}, false},
		{Query{Anime: true, Title: "Редирект торрента", Original: "Redirect Torrent", Year: 2020}, true},
		{Query{Anime: true, Title: "Редирект страницы", Original: "Redirect Page", Year: 2020}, true},
	} {
		rows, err := senuSearch(t.Context(), mock.URL, tc.query)
		if len(rows) != 0 || (err != nil) != tc.wantErr {
			t.Fatalf("case %d rows %d err %v (wantErr %v)", i, len(rows), err, tc.wantErr)
		}
	}
	if evilCalls.Load() != 0 {
		t.Fatalf("external host contacted %d times", evilCalls.Load())
	}
	if unexpected.Load() != 0 || media9001.Load() != 1 || media9003.Load() != 1 {
		t.Fatalf("unexpected requests: unexpected=%d private=%d redirect=%d", unexpected.Load(), media9001.Load(), media9003.Load())
	}
}

func TestSenuRefusesIndexRedirect(t *testing.T) {
	senuResetCache(t)
	var evilCalls atomic.Int32
	evil := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		evilCalls.Add(1)
		http.Error(w, "stolen", http.StatusBadRequest)
	}))
	defer evil.Close()
	mock := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		http.Redirect(w, r, evil.URL+"/index.json", http.StatusFound)
	}))
	defer mock.Close()
	rows, err := senuSearch(t.Context(), mock.URL, Query{Anime: true, Title: "Круг", Original: "Circle", Year: 2022})
	if len(rows) != 0 || !errors.Is(err, errCatalog) || evilCalls.Load() != 0 {
		t.Fatalf("index redirect followed: rows %d err %v evil %d", len(rows), err, evilCalls.Load())
	}
}

func TestSenuIndexCacheTTLAndBound(t *testing.T) {
	senuResetCache(t)
	var calls atomic.Int32
	var version atomic.Int32
	version.Store(1)
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		calls.Add(1)
		title := "one"
		if version.Load() == 2 {
			title = "two"
		}
		fmt.Fprint(w, senuIndexJSON(senuTestIndexEntry{Title: title, Content: "Original", Date: "2020-01-01T00:00:00Z", Permalink: "https://senu.pro/p/1/"}))
	}))
	defer server.Close()
	site, err := senuParseOrigin(server.URL)
	if err != nil {
		t.Fatal(err)
	}
	var nowUnix atomic.Int64
	nowUnix.Store(1000)
	senuIndexes.mu.Lock()
	senuIndexes.now = func() time.Time { return time.Unix(nowUnix.Load(), 0) }
	senuIndexes.mu.Unlock()
	rows, err := senuLoadIndex(t.Context(), site)
	if err != nil || len(rows) != 1 || rows[0].Title != "one" || calls.Load() != 1 {
		t.Fatalf("first load rows %v err %v calls %d", rows, err, calls.Load())
	}
	version.Store(2)
	rows, err = senuLoadIndex(t.Context(), site)
	if err != nil || len(rows) != 1 || rows[0].Title != "one" || calls.Load() != 1 {
		t.Fatalf("cache miss rows %v err %v calls %d", rows, err, calls.Load())
	}
	nowUnix.Add(int64((senuIndexTTL + time.Second) / time.Second))
	rows, err = senuLoadIndex(t.Context(), site)
	if err != nil || len(rows) != 1 || rows[0].Title != "two" || calls.Load() != 2 {
		t.Fatalf("expired cache rows %v err %v calls %d", rows, err, calls.Load())
	}

	cache := newSenuIndexCache()
	current := time.Unix(1000, 0)
	cache.now = func() time.Time { return current }
	for i := 0; i < senuIndexMaxOrigins+1; i++ {
		cache.put(fmt.Sprintf("origin-%d", i), []senuIndexEntry{{Title: fmt.Sprintf("%d", i)}})
		current = current.Add(time.Second)
	}
	if len(cache.entries) != senuIndexMaxOrigins {
		t.Fatalf("cache grew to %d", len(cache.entries))
	}
	if _, ok := cache.get("origin-0"); ok {
		t.Fatal("oldest origin was not evicted")
	}
	if _, ok := cache.get("origin-1"); !ok {
		t.Fatal("recent origin missing")
	}
}

func TestSenuDuplicateStudioAndAudioVeto(t *testing.T) {
	q := Query{Anime: true, Title: "Круг", Original: "Circle", Year: 2022, Season: 1, Episode: 1}
	hash := strings.Repeat("a", 40)
	senuRow := Result{ID: ReleaseID(hash, q), Hash: hash, Title: q.Title, Provider: "SENU", Studios: []string{"SENU"},
		Audio: "Русская озвучка", Seeds: -1, Height: 1080, Codec: "H.264"}
	indexRow := Result{ID: ReleaseID(hash, q), Hash: hash, Title: q.Title, Provider: "RuTracker.RU",
		Audio: "Русский дубляж", Seeds: 50, Height: 720, Codec: "HEVC", Bytes: 123456}
	trackerStudioRow := indexRow
	trackerStudioRow.Studios = []string{"AniLibria"}
	otherStudioRow := Result{ID: ReleaseID(hash, q), Hash: hash, Title: q.Title, Provider: "AniLiberty",
		Studios: []string{"AniLiberty"}, Audio: "Русская озвучка", Seeds: 10, Height: 1080, Codec: "H.264"}
	plainRow := Result{ID: ReleaseID(hash, q), Hash: hash, Title: q.Title, Provider: "RuTracker.RU",
		Audio: "Русский дубляж", Seeds: 50, Height: 1080, Codec: "H.264"}
	sources := func(senuFirst bool, senuValue, indexValue Result) []lookup {
		senuSource := lookup(func(context.Context) ([]Result, error) {
			if senuFirst {
				return []Result{senuValue}, nil
			}
			time.Sleep(25 * time.Millisecond)
			return []Result{senuValue}, nil
		})
		indexSource := lookup(func(context.Context) ([]Result, error) {
			if senuFirst {
				time.Sleep(25 * time.Millisecond)
			}
			return []Result{indexValue}, nil
		})
		return []lookup{senuSource, indexSource}
	}

	for _, tc := range []struct {
		name      string
		senuFirst bool
	}{
		{"senu first", true},
		{"index first", false},
	} {
		t.Run("duplicate "+tc.name, func(t *testing.T) {
			rows, status, err := collectSources(t.Context(), q, sources(tc.senuFirst, senuRow, indexRow), time.Second, 2, 0)
			if err != nil || status.Completed != 2 || len(rows) != 1 {
				t.Fatalf("rows %d status %v err %v", len(rows), status, err)
			}
			row := rows[0]
			if row.Provider != "SENU" || strings.Join(row.Studios, "") != "SENU" || row.Seeds != 50 ||
				row.Height != 720 || row.Codec != "HEVC" || row.Bytes != 123456 || row.Audio != "Русский дубляж" {
				t.Fatalf("bad SENU duplicate: %+v", row)
			}
		})
		t.Run("tracker studio "+tc.name, func(t *testing.T) {
			rows, status, err := collectSources(t.Context(), q, sources(tc.senuFirst, senuRow, trackerStudioRow), time.Second, 2, 0)
			if err != nil || status.Completed != 2 || len(rows) != 1 {
				t.Fatalf("rows %d status %v err %v", len(rows), status, err)
			}
			row := rows[0]
			if row.Provider != "RuTracker.RU" || strings.Join(row.Studios, "|") != "AniLibria" || row.Seeds != 50 ||
				row.Height != 720 || row.Codec != "HEVC" || row.Bytes != 123456 {
				t.Fatalf("tracker studio replaced: %+v", row)
			}
		})
		t.Run("other providers "+tc.name, func(t *testing.T) {
			rows, status, err := collectSources(t.Context(), q, sources(tc.senuFirst, otherStudioRow, plainRow), time.Second, 2, 0)
			if err != nil || status.Completed != 2 || len(rows) != 1 {
				t.Fatalf("rows %d status %v err %v", len(rows), status, err)
			}
			row := rows[0]
			if row.Provider != "RuTracker.RU" || len(row.Studios) != 0 || row.Seeds != 50 ||
				row.Height != 1080 || row.Codec != "H.264" {
				t.Fatalf("studio leaked between other providers: %+v", row)
			}
		})
		t.Run("veto "+tc.name, func(t *testing.T) {
			veto := Result{Hash: hash, noRussianAudio: true}
			rows, status, err := collectSources(t.Context(), q, sources(tc.senuFirst, senuRow, veto), time.Second, 2, 0)
			if err != nil || status.Completed != 2 || len(rows) != 0 {
				t.Fatalf("audio veto bypassed: rows %+v status %v err %v", rows, status, err)
			}
		})
	}
}

func TestSenuPrivateCatalogDoesNotFanOut(t *testing.T) {
	senuResetCache(t)
	var total, senuCalls atomic.Int32
	mock := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		total.Add(1)
		if r.URL.Path == "/search/index.json" {
			senuCalls.Add(1)
		}
		if r.URL.Path != "/api/v2.0/indexers/all/results" {
			t.Errorf("unexpected private-catalog request %s", r.URL.Path)
			http.NotFound(w, r)
			return
		}
		if r.URL.Query().Get("is_serial") != "2" {
			t.Errorf("unexpected query %s", r.URL.RawQuery)
		}
		fmt.Fprint(w, `{"Results":[]}`)
	}))
	defer mock.Close()
	q := Query{Anime: true, Title: "Фрирен", Original: "Sousou no Frieren", Year: 2023, Season: 1, Episode: 1, Shiki: 52991, Liberty: 9542}
	rows, report, err := SearchAll(t.Context(), mock.URL, q)
	if err != nil || len(rows) != 0 || report != (Report{1, 1}) || total.Load() != 1 || senuCalls.Load() != 0 {
		t.Fatalf("private catalog fanned out: rows %d report %v err %v total %d senu %d", len(rows), report, err, total.Load(), senuCalls.Load())
	}
}

func TestSenuLive(t *testing.T) {
	if os.Getenv("VESPER_SENU_LIVE") != "1" {
		t.Skip("set VESPER_SENU_LIVE=1 to check senu.pro")
	}
	senuResetCache(t)
	ctx, cancel := context.WithTimeout(t.Context(), 30*time.Second)
	defer cancel()
	episode := Query{Anime: true, Title: "Человек-бензопила", Original: "Chainsaw Man", Year: 2022, Season: 1, Episode: 2}
	rows, err := senuSearch(ctx, senuOrigin, episode)
	if err != nil || len(rows) == 0 {
		t.Fatalf("live episode rows %d, err %v", len(rows), err)
	}
	row := rows[0]
	if row.Provider != "SENU" || strings.Join(row.Studios, "") != "SENU" || row.Audio != "Русская озвучка" ||
		row.Height != 1080 || row.Codec != "H.264" || row.Bytes <= 0 || row.Hash == "" ||
		row.ID != ReleaseID(row.Hash, episode) || row.FirstSeason != 1 || row.LastSeason != 1 ||
		row.FirstEpisode != 1 || row.LastEpisode != 12 {
		t.Fatalf("unexpected live episode row: %+v", row)
	}
	t.Logf("live 1643 episode 2: hash=%s height=%d codec=%s bytes=%d", row.Hash, row.Height, row.Codec, row.Bytes)

	movie := Query{Anime: true, Title: "Твоё имя", Original: "Your Name", Year: 2016}
	movieRows, err := senuSearch(ctx, senuOrigin, movie)
	if err != nil || len(movieRows) == 0 {
		t.Fatalf("live movie rows %d, err %v", len(movieRows), err)
	}
	movieRow := movieRows[0]
	if movieRow.Provider != "SENU" || strings.Join(movieRow.Studios, "") != "SENU" || movieRow.Audio != "Русская озвучка" ||
		movieRow.Height != 720 || movieRow.Codec != "" || movieRow.Bytes != senuYourNameSize || movieRow.Hash == "" ||
		movieRow.FirstSeason != 0 || movieRow.LastSeason != 0 || movieRow.FirstEpisode != 0 || movieRow.LastEpisode != 0 {
		t.Fatalf("unexpected live movie row: %+v", movieRow)
	}
	t.Logf("live 1579 movie: hash=%s height=%d bytes=%d", movieRow.Hash, movieRow.Height, movieRow.Bytes)

	for name, query := range map[string]Query{
		"wrong title":    {Anime: true, Title: "Человек", Original: "Chainsaw Man", Year: 2022, Season: 1, Episode: 2},
		"wrong original": {Anime: true, Title: "Человек-бензопила", Original: "Chainsaw Man 2", Year: 2022, Season: 1, Episode: 2},
		"wrong year":     {Anime: true, Title: "Человек-бензопила", Original: "Chainsaw Man", Year: 2021, Season: 1, Episode: 2},
		"wrong season":   {Anime: true, Title: "Человек-бензопила", Original: "Chainsaw Man", Year: 2022, Season: 2, Episode: 2},
		"wrong type":     {Anime: true, Title: "Твоё имя", Original: "Your Name", Year: 2016, Season: 1, Episode: 1},
		"subtitles":      {Anime: true, Title: "Перерождение безработного 2", Original: "Mushoku Tensei II: Isekai Ittara Honki Dasu", Year: 2023, Season: 1, Episode: 1},
	} {
		badRows, badErr := senuSearch(ctx, senuOrigin, query)
		if badErr != nil || len(badRows) != 0 {
			t.Fatalf("live negative %s rows %d err %v", name, len(badRows), badErr)
		}
	}
}
