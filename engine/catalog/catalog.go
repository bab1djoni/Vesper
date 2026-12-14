// Package catalog matches metadata from the index and public search pages.
package catalog

import (
	"context"
	"crypto/sha256"
	"encoding/base32"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"regexp"
	"strconv"
	"strings"
	"time"
)

type Query struct {
	Title    string `json:"title"`
	Original string `json:"original"`
	Year     int    `json:"year"`
	Season   int    `json:"season"`
	Episode  int    `json:"episode"`
	Chiq     bool   `json:"chiq"`
	Anime    bool   `json:"anime,omitempty"`
	Shiki    int    `json:"shiki,omitempty"`
	Liberty  int    `json:"liberty,omitempty"`
}

type Result struct {
	noRussianAudio bool     // internal veto across duplicate sources, never serialized
	ID             string   `json:"id"`
	Hash           string   `json:"-"`
	Title          string   `json:"title"`
	Provider       string   `json:"provider"`
	Audio          string   `json:"audio"`
	Studios        []string `json:"studios,omitempty"`
	Codec          string   `json:"codec"`
	Height         int      `json:"height"`
	Bytes          int64    `json:"bytes"`
	Seeds          int      `json:"seeds"`
	FirstSeason    int      `json:"-"`
	LastSeason     int      `json:"-"`
	FirstEpisode   int      `json:"-"`
	LastEpisode    int      `json:"-"`
}

type release struct {
	indexed                                                           bool
	Tracker, TrackerID, Title, Description, InfoHash, MagnetURI, Link string
	Seeders                                                           *int
	Size                                                              float64
	Languages                                                         []string
	FFprobe                                                           []struct {
		Kind   string `json:"codec_type"`
		Codec  string `json:"codec_name"`
		Height int
		Tags   struct{ Language, Title string }
	}
	Info struct {
		Name, OriginalName string
		Year               int `json:"relased"` // JacRed's TorrentInfo field name
		Quality            int
		Seasons            []int
		Voices             []string
	}
}

const defaultOrigin = "https://jac.red"
const maxResponse = 6 << 20

var (
	errInvalid = errors.New("некорректный запрос каталога")
	errCatalog = errors.New("каталог недоступен")
	errFormat  = errors.New("некорректный ответ каталога")
	client     = &http.Client{
		Timeout:       14 * time.Second,
		CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse },
	}
)

func (q Query) valid() bool {
	return len(q.Title) <= 1024 && len(q.Original) <= 1024 && words(q.Title) != "" &&
		(q.Year == 0 || q.Year >= 1870 && q.Year <= 2200) &&
		(q.Season == 0 && q.Episode == 0 || q.Season > 0 && q.Season <= 999 && q.Episode > 0 && q.Episode <= 99999)
}

func address(origin string, q Query) (string, error) {
	if origin == "" {
		origin = defaultOrigin
	}
	u, err := url.Parse(origin)
	if err != nil || (u.Scheme != "https" && u.Scheme != "http") || u.Hostname() == "" || u.User != nil ||
		u.EscapedPath() != "" && u.EscapedPath() != "/" || u.RawQuery != "" || u.ForceQuery || strings.Contains(origin, "#") ||
		strings.HasSuffix(u.Host, ":") || !q.valid() {
		return "", errInvalid
	}
	if p := u.Port(); p != "" {
		port, err := strconv.Atoi(p)
		if err != nil || port < 1 || port > 65535 {
			return "", errInvalid
		}
	}
	// The card request retains ffprobe, languages and season data omitted by the feed's query-only response.
	search := q.Original
	if search == "" {
		search = q.Title
	}
	kind := "1"
	if q.Season > 0 {
		kind = "2"
	}
	u.Path = "/api/v2.0/indexers/all/results"
	u.RawQuery = url.Values{
		"query": {search}, "title": {q.Title}, "title_original": {q.Original},
		"year": {strconv.Itoa(q.Year)}, "is_serial": {kind},
	}.Encode()
	return u.String(), nil
}

// The JSON index is one source. Only its parsed metadata enters the merged result.
func indexSearch(ctx context.Context, origin string, query Query) ([]Result, error) {
	query.Title = strings.TrimSpace(query.Title)
	query.Original = strings.TrimSpace(query.Original)
	uri, err := address(origin, query)
	if err != nil {
		return nil, err
	}
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, uri, nil)
	if err != nil {
		return nil, errInvalid
	}
	req.Header.Set("Accept", "application/json")
	req.Header.Set("User-Agent", "Vesper/1.7")
	response, err := client.Do(req)
	if err != nil {
		if ctx.Err() != nil {
			return nil, ctx.Err()
		}
		return nil, errCatalog
	}
	defer response.Body.Close()
	if response.StatusCode != http.StatusOK {
		return nil, errCatalog
	}
	if response.ContentLength > maxResponse {
		return nil, errFormat
	}
	found := make(map[string]Result)
	err = decode(ctx, response.Body, func(r release) {
		r.indexed = true
		row, ok := r.match(query)
		if !ok {
			// A title on a second site must not override contradictory audio metadata.
			if hash := r.hash(); hash != "" && len(r.FFprobe) > 0 && r.russianAudio() == "" {
				for _, stream := range r.FFprobe {
					if stream.Kind == "audio" {
						found[hash] = Result{Hash: hash, noRussianAudio: true}
						break
					}
				}
			}
			return
		}
		if prior, ok := found[row.Hash]; !ok || !prior.noRussianAudio && compare(row, prior, query.Chiq) < 0 {
			found[row.Hash] = row
		}
	})
	if ctx.Err() != nil {
		return nil, ctx.Err()
	}
	if err != nil {
		return nil, err
	}
	list := make([]Result, 0, len(found))
	for _, r := range found {
		list = append(list, r)
	}
	return list, nil
}

// Decode rows one at a time. An unusually large result or a malformed field in
// one release shouldn't turn the entire response into a second in-memory catalog.
func decode(ctx context.Context, body io.Reader, consume func(release)) error {
	limited := &io.LimitedReader{R: body, N: maxResponse + 1}
	reader := json.NewDecoder(limited)
	delimiter := func(want json.Delim) bool { token, err := reader.Token(); return err == nil && token == want }
	if !delimiter('{') {
		return errFormat
	}
	seen := false
	var data json.RawMessage
	for reader.More() {
		key, err := reader.Token()
		field, ok := key.(string)
		if err != nil || !ok {
			return errFormat
		}
		if !strings.EqualFold(field, "results") {
			if reader.Decode(&data) != nil {
				return errFormat
			}
			continue
		}
		if seen || !delimiter('[') {
			return errFormat
		}
		seen = true
		for i := 0; reader.More(); i++ {
			if ctx.Err() != nil {
				return ctx.Err()
			}
			if i >= 8192 || reader.Decode(&data) != nil {
				return errFormat
			}
			var row release
			if len(data) <= 128*1024 && json.Unmarshal(data, &row) == nil {
				consume(row)
			}
		}
		if !delimiter(']') {
			return errFormat
		}
	}
	if !delimiter('}') || !seen {
		return errFormat
	}
	if _, err := reader.Token(); err != io.EOF || limited.N == 0 {
		return errFormat
	}
	return nil
}

func provider(s string) string {
	switch strings.ToLower(strings.TrimSpace(s)) {
	case "rutor", "rutor.info", "rutor.org", "rutor.is":
		return "RuTor"
	case "rutracker", "rutracker.org", "rutracker-ru", "rutracker.ru":
		return "RuTracker.RU"
	case "thepiratebay10.xyz", "thepiratebay.org", "thepiratebay", "the pirate bay", "tpb":
		return "The Pirate Bay"
	case "kinozal", "kinozal.tv", "kinozal.me":
		return "Кинозал"
	case "nnmclub", "nnmclub.to", "nnm-club", "nnmclub.me":
		return "NNM-Club"
	case "megapeer", "megapeer.vip", "megapeer.org", "megapeer.ru":
		return "MegaPeer"
	}
	return ""
}

func hashOf(s string) string {
	switch len(s) {
	case 40:
		if _, err := hex.DecodeString(s); err == nil {
			return strings.ToLower(s)
		}
	case 32:
		if b, err := base32.StdEncoding.DecodeString(strings.ToUpper(s)); err == nil && len(b) == 20 {
			return hex.EncodeToString(b)
		}
	}
	return ""
}

func (r release) hash() string {
	hash := hashOf(r.InfoHash)
	magnet := r.MagnetURI
	if magnet == "" && strings.HasPrefix(r.Link, "magnet:?") {
		magnet = r.Link
	}
	if magnet == "" {
		return hash
	}
	if !strings.HasPrefix(magnet, "magnet:?") || len(magnet) > 16384 {
		return ""
	}
	args, _ := url.ParseQuery(strings.TrimPrefix(magnet, "magnet:?"))
	for _, xt := range args["xt"] {
		if !strings.HasPrefix(strings.ToLower(xt), "urn:btih:") {
			continue
		}
		value := hashOf(xt[len("urn:btih:"):])
		if value == "" || hash != "" && hash != value {
			return ""
		}
		hash = value
	}
	return hash
}

// ReleaseID identifies a particular episode in a release without exposing the hash on the wire.
func ReleaseID(hash string, q Query) string {
	digest := sha256.Sum256([]byte(fmt.Sprintf("vesper/catalog/%s/%d/%d/%d", strings.ToLower(hash), q.Year, q.Season, q.Episode)))
	return "local_" + base64.RawURLEncoding.EncodeToString(digest[:])
}

func (r release) match(q Query) (Result, bool) {
	source := r.source()
	if source == "" || len(r.Title) > 4096 || len(r.Description) > 8192 {
		return Result{}, false
	}
	hash := r.hash()
	if hash == "" {
		return Result{}, false
	}
	pack, ok := r.matchesTitle(q)
	if !ok {
		return Result{}, false
	}
	audio := r.russianAudio()
	if audio == "" {
		return Result{}, false
	}
	result := Result{ID: ReleaseID(hash, q), Hash: hash, Title: q.Title, Provider: source,
		Audio: audio, Seeds: -1, FirstSeason: pack.first, LastSeason: pack.last, FirstEpisode: pack.start, LastEpisode: pack.end}
	if r.Seeders != nil && *r.Seeders >= 0 {
		result.Seeds = *r.Seeders
	}
	if r.Size > 0 && r.Size < 1<<53 {
		result.Bytes = int64(r.Size)
	}
	if q.Anime {
		result.Studios = r.studios()
	}
	result.Height, result.Codec = r.format()
	return result, true
}

var (
	resolution = regexp.MustCompile(`(?i)(?:^|[^0-9])(2160|1440|1080|720|576|480|360)[pi](?:[^0-9]|$)`)
	dimensions = regexp.MustCompile(`(?i)\d{3,4}\s*[xх×]\s*(2160|1440|1080|720|576|480|360)(?:[^0-9]|$)`)
	fourK      = regexp.MustCompile(`(?i)\b(?:4k|uhd)\b`)
	codecs     = []struct {
		pattern *regexp.Regexp
		name    string
	}{
		{regexp.MustCompile(`(?i)\bav[ .-]?1\b`), "AV1"},
		{regexp.MustCompile(`(?i)\b(?:[hx][. -]?265|hevc)\b`), "HEVC"},
		{regexp.MustCompile(`(?i)\b(?:[hx][. -]?264|avc)\b`), "H.264"},
		{regexp.MustCompile(`(?i)\bvp9\b`), "VP9"},
	}
)

func (r release) format() (int, string) {
	height := r.Info.Quality
	if height < 240 || height > 4320 {
		height = 0
	}
	if m := resolution.FindStringSubmatch(r.Title); m != nil {
		height, _ = strconv.Atoi(m[1])
	} else if m := dimensions.FindStringSubmatch(r.Title); m != nil {
		height, _ = strconv.Atoi(m[1])
	} else if fourK.MatchString(r.Title) {
		height = 2160
	}
	for _, ff := range r.FFprobe {
		if ff.Kind != "video" {
			continue
		}
		if height == 0 && ff.Height > 0 && ff.Height <= 4320 {
			height = ff.Height
		}
		for _, c := range codecs {
			if c.pattern.MatchString(ff.Codec) {
				return height, c.name
			}
		}
	}
	for _, c := range codecs {
		if c.pattern.MatchString(r.Title) {
			return height, c.name
		}
	}
	return height, ""
}

func rank(r Result, chiq bool) int {
	score := 0
	if r.Seeds < 0 {
		score += 1000
	} else if r.Seeds == 0 {
		score += 2000
	}
	if chiq && r.Codec == "AV1" {
		score += 500
	}
	switch r.Height {
	case 1080:
	case 2160:
		score += 10
	case 720:
		score += 20
	default:
		score += 30
	}
	switch r.Codec {
	case "H.264":
	case "HEVC":
		score += 1
	case "":
		score += 3
	default:
		score += 2
	}
	return score
}

func compare(a, b Result, chiq bool) int {
	if n := rank(a, chiq) - rank(b, chiq); n != 0 {
		return n
	}
	if a.Seeds > b.Seeds {
		return -1
	}
	if b.Seeds > a.Seeds {
		return 1
	}
	if n := strings.Compare(a.ID, b.ID); n != 0 {
		return n
	}
	return strings.Compare(a.Provider, b.Provider)
}
