package catalog

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"io"
	"math"
	"net/http"
	"net/url"
	"regexp"
	"slices"
	"strconv"
	"strings"
	"sync"
	"time"

	"github.com/anacrolix/torrent/bencode"
	"github.com/anacrolix/torrent/metainfo"
	"golang.org/x/net/html"
)

// SENU is a single public archive. Only its own index, pages and /media/ID.torrent
// files are ever fetched. Trackers from a torrent are ignored and never retained.
const (
	senuOrigin          = "https://senu.pro"
	senuSearchTimeout   = 5 * time.Second
	senuIndexTTL        = 10 * time.Minute
	senuIndexMaxOrigins = 4
	senuIndexMaxEntries = 4096
	senuIndexLimit      = 2 << 20
	senuPageLimit       = 1 << 20
	senuTorrentLimit    = 4 << 20
	senuMaxPages        = 4
	senuMaxTorrents     = 8
	senuMaxFiles        = 4096
)

var (
	errSenuPrivate       = errors.New("private torrent")
	senuMediaPath        = regexp.MustCompile(`^/media/[0-9]{1,12}\.torrent$`)
	senuPagePathRe       = regexp.MustCompile(`^/p/[A-Za-z0-9_-]{1,64}/$`)
	senuTrailingBracket  = regexp.MustCompile(`\s*\[([^\]]*)\]\s*$`)
	senuMarkerToken      = regexp.MustCompile(`(?i)(?:^|[^a-zа-яё])(?:тв|tv|ова|ova|она|ona|фильм|film|movie|спешл|спэшл|special)(?:[^a-zа-яё]|$)`)
	senuBracketSeason    = regexp.MustCompile(`(?i)^(?:тв|tv)\s*[-–—]?\s*(\d{1,2})?$`)
	senuSeasonAfter      = regexp.MustCompile(`(?i)(?:season|сезон[а-яё]*)\s*[-:]?\s*(\d{1,2})`)
	senuSeasonBefore     = regexp.MustCompile(`(?i)(?:^|[^0-9])(\d{1,2})\s*(?:-?(?:й|ой|ий)|st|nd|rd|th)?\s*(?:season|сезон[а-яё]*)`)
	senuSeasonWord       = regexp.MustCompile(`(?i)(перв|втор|трет|четв[её]рт|пят|шест|седьм|восьм|девят|десят)\p{L}*\s+сезон`)
	senuEpisodeCount     = regexp.MustCompile(`(?i)(\d{1,5})\s*(?:эп(?:изод\w*)?\.?|episodes?|eps?)(?:[^a-zа-яё]|$)`)
	senuYearPattern      = regexp.MustCompile(`(?:^|[^0-9])((?:18|19|20)[0-9]{2})(?:[^0-9]|$)`)
	senuAnyBracket       = regexp.MustCompile(`\[([^\]]*)\]`)
	senuSubtitleOnlyText = regexp.MustCompile(`(?i)(?:только|лишь)\s+(?:перевед[её]нн\p{L}*\s+)?субтитр|(?:^|[^а-яё])без\s+озвучки(?:[^а-яё]|$)`)
)

type senuIndexEntry struct {
	Title     string `json:"title"`
	Content   string `json:"content"`
	Date      string `json:"date"`
	Permalink string `json:"permalink"`
}

type senuCachedIndex struct {
	fetched time.Time
	rows    []senuIndexEntry
}

type senuIndexCache struct {
	mu      sync.Mutex
	entries map[string]senuCachedIndex
	now     func() time.Time
	ttl     time.Duration
}

func newSenuIndexCache() *senuIndexCache {
	return &senuIndexCache{entries: make(map[string]senuCachedIndex), now: time.Now, ttl: senuIndexTTL}
}

var senuIndexes = newSenuIndexCache()

func (c *senuIndexCache) get(origin string) ([]senuIndexEntry, bool) {
	c.mu.Lock()
	defer c.mu.Unlock()
	item, ok := c.entries[origin]
	if !ok {
		return nil, false
	}
	if c.now().Sub(item.fetched) >= c.ttl {
		delete(c.entries, origin)
		return nil, false
	}
	return item.rows, true
}

func (c *senuIndexCache) put(origin string, rows []senuIndexEntry) {
	c.mu.Lock()
	defer c.mu.Unlock()
	if _, ok := c.entries[origin]; !ok && len(c.entries) >= senuIndexMaxOrigins {
		oldest := ""
		var when time.Time
		for key, value := range c.entries {
			if oldest == "" || value.fetched.Before(when) {
				oldest = key
				when = value.fetched
			}
		}
		delete(c.entries, oldest)
	}
	c.entries[origin] = senuCachedIndex{fetched: c.now(), rows: rows}
}

type senuSite struct {
	origin string
	url    *url.URL
}

func senuParseOrigin(origin string) (senuSite, error) {
	if origin == "" {
		origin = senuOrigin
	}
	u, err := url.Parse(origin)
	if err != nil || (u.Scheme != "https" && u.Scheme != "http") || u.Hostname() == "" || u.User != nil ||
		u.EscapedPath() != "" && u.EscapedPath() != "/" || u.RawQuery != "" || u.ForceQuery || u.Opaque != "" ||
		strings.Contains(origin, "#") || strings.HasSuffix(u.Host, ":") {
		return senuSite{}, errInvalid
	}
	if p := u.Port(); p != "" {
		port, err := strconv.Atoi(p)
		if err != nil || port < 1 || port > 65535 {
			return senuSite{}, errInvalid
		}
	}
	base := u.Scheme + "://" + u.Host
	parsed, err := url.Parse(base)
	if err != nil {
		return senuSite{}, errInvalid
	}
	return senuSite{origin: base, url: parsed}, nil
}

func senuPagePath(site senuSite, ref string) string {
	u, err := url.Parse(strings.TrimSpace(ref))
	if err != nil || u.User != nil || u.RawQuery != "" || u.Fragment != "" || u.ForceQuery || u.Opaque != "" {
		return ""
	}
	if u.Scheme != "" || u.Host != "" {
		if !strings.EqualFold(u.Scheme, site.url.Scheme) || !strings.EqualFold(u.Host, site.url.Host) {
			return ""
		}
	}
	if !senuPagePathRe.MatchString(u.Path) || strings.Contains(u.Path, "..") {
		return ""
	}
	return (&url.URL{Path: u.Path}).EscapedPath()
}

func senuGet(ctx context.Context, uri, accept string) (*http.Response, error) {
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, uri, nil)
	if err != nil {
		return nil, errInvalid
	}
	req.Header.Set("Accept", accept)
	req.Header.Set("User-Agent", "Vesper/1.8.2")
	resp, err := client.Do(req)
	if err != nil {
		if ctx.Err() != nil {
			return nil, ctx.Err()
		}
		return nil, errCatalog
	}
	return resp, nil
}

func senuLoadIndex(ctx context.Context, site senuSite) ([]senuIndexEntry, error) {
	if rows, ok := senuIndexes.get(site.origin); ok {
		return rows, nil
	}
	resp, err := senuGet(ctx, site.origin+"/search/index.json", "application/json")
	if err != nil {
		return nil, err
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		return nil, errCatalog
	}
	if resp.ContentLength > senuIndexLimit {
		return nil, errFormat
	}
	data, err := io.ReadAll(io.LimitReader(resp.Body, senuIndexLimit+1))
	if err != nil {
		if ctx.Err() != nil {
			return nil, ctx.Err()
		}
		return nil, errCatalog
	}
	if len(data) > senuIndexLimit || ctx.Err() != nil {
		if ctx.Err() != nil {
			return nil, ctx.Err()
		}
		return nil, errFormat
	}
	trimmed := bytes.TrimSpace(data)
	if len(trimmed) == 0 || trimmed[0] != '[' {
		return nil, errFormat
	}
	var raw []senuIndexEntry
	if json.Unmarshal(trimmed, &raw) != nil || len(raw) > senuIndexMaxEntries {
		return nil, errFormat
	}
	rows := make([]senuIndexEntry, 0, len(raw))
	for _, entry := range raw {
		entry.Title = strings.TrimSpace(entry.Title)
		entry.Content = strings.TrimSpace(entry.Content)
		entry.Permalink = strings.TrimSpace(entry.Permalink)
		if entry.Title == "" || entry.Permalink == "" || len(entry.Title) > 4096 || len(entry.Content) > 8192 || len(entry.Permalink) > 2048 {
			continue
		}
		rows = append(rows, entry)
	}
	senuIndexes.put(site.origin, rows)
	return rows, nil
}

func senuStripBrackets(s string) string {
	for {
		loc := senuTrailingBracket.FindStringSubmatchIndex(s)
		if loc == nil || !senuMarkerToken.MatchString(s[loc[2]:loc[3]]) {
			return strings.TrimSpace(s)
		}
		s = strings.TrimSpace(s[:loc[0]])
	}
}

func senuAliasKeys(raw string) []string {
	raw = strings.TrimSpace(raw)
	if raw == "" {
		return nil
	}
	parts := []string{raw}
	parts = append(parts, strings.Split(raw, " / ")...)
	parts = append(parts, strings.Split(raw, " | ")...)
	var keys []string
	seen := make(map[string]bool)
	for _, part := range parts {
		key := words(senuStripBrackets(part))
		if key == "" || seen[key] {
			continue
		}
		seen[key] = true
		keys = append(keys, key)
	}
	return keys
}

func senuKeysMatch(names map[string]bool, raw string) bool {
	if raw == "" {
		return true
	}
	for _, key := range senuAliasKeys(raw) {
		if names[key] {
			return true
		}
	}
	return false
}

func senuIndexHit(entry senuIndexEntry, q Query) bool {
	names := make(map[string]bool)
	for _, key := range senuAliasKeys(entry.Title) {
		names[key] = true
	}
	original := entry.Content
	if i := strings.IndexByte(original, '\n'); i >= 0 {
		original = original[:i]
	}
	for _, key := range senuAliasKeys(original) {
		names[key] = true
	}
	return senuKeysMatch(names, q.Title) && senuKeysMatch(names, q.Original)
}

type senuCandidate struct {
	path  string
	entry senuIndexEntry
}

func senuCandidates(site senuSite, entries []senuIndexEntry, q Query) []senuCandidate {
	var preferred, rest []senuCandidate
	seen := make(map[string]bool)
	yearPrefix := strconv.Itoa(q.Year)
	for _, entry := range entries {
		if !senuIndexHit(entry, q) {
			continue
		}
		path := senuPagePath(site, entry.Permalink)
		if path == "" || seen[path] {
			continue
		}
		seen[path] = true
		candidate := senuCandidate{path: path, entry: entry}
		if q.Year > 0 && strings.HasPrefix(entry.Date, yearPrefix+"-") {
			preferred = append(preferred, candidate)
		} else {
			rest = append(rest, candidate)
		}
	}
	candidates := append(preferred, rest...)
	if len(candidates) > senuMaxPages {
		candidates = candidates[:senuMaxPages]
	}
	return candidates
}

func senuBracketText(n *html.Node, match func(*html.Node) bool) *html.Node {
	if n.Type == html.ElementNode && match(n) {
		return n
	}
	for child := n.FirstChild; child != nil; child = child.NextSibling {
		if found := senuBracketText(child, match); found != nil {
			return found
		}
	}
	return nil
}

func senuCollectElements(n *html.Node, match func(*html.Node) bool, out *[]*html.Node) {
	if n.Type == html.ElementNode && match(n) {
		*out = append(*out, n)
	}
	for child := n.FirstChild; child != nil; child = child.NextSibling {
		senuCollectElements(child, match, out)
	}
}

func senuHasClass(n *html.Node, class string) bool {
	for _, item := range strings.Fields(attr(n, "class")) {
		if item == class {
			return true
		}
	}
	return false
}

func senuText(n *html.Node) string {
	if n == nil {
		return ""
	}
	return strings.Join(strings.Fields(visible(n)), " ")
}

type senuTorrentLink struct {
	path string
	text string
}

type senuPage struct {
	title        string
	subtitle     string
	kind         string
	year         int
	seasons      []int
	episodes     int
	voices       string
	names        map[string]bool
	torrents     []senuTorrentLink
	subtitleOnly bool
}

func senuAddSeason(set map[int]bool, value int) {
	if value > 0 && value <= 99 {
		set[value] = true
	}
}

func senuSortedSeasons(set map[int]bool) []int {
	if len(set) == 0 {
		return nil
	}
	values := make([]int, 0, len(set))
	for value := range set {
		values = append(values, value)
	}
	slices.Sort(values)
	return values
}

func senuPageSeasons(title, subtitle string) []int {
	set := make(map[int]bool)
	for _, bracket := range senuAnyBracket.FindAllStringSubmatch(title, -1) {
		for _, part := range strings.Split(bracket[1], ",") {
			if m := senuBracketSeason.FindStringSubmatch(strings.TrimSpace(part)); m != nil {
				value := 1
				if m[1] != "" {
					value, _ = strconv.Atoi(m[1])
				}
				senuAddSeason(set, value)
			}
		}
	}
	if len(set) != 0 {
		return senuSortedSeasons(set)
	}
	text := senuStripBrackets(title) + " " + subtitle
	for _, m := range senuSeasonAfter.FindAllStringSubmatch(text, -1) {
		value, _ := strconv.Atoi(m[1])
		senuAddSeason(set, value)
	}
	for _, m := range senuSeasonBefore.FindAllStringSubmatch(text, -1) {
		value, _ := strconv.Atoi(m[1])
		senuAddSeason(set, value)
	}
	for _, m := range senuSeasonWord.FindAllStringSubmatch(text, -1) {
		stem := strings.ToLower(m[1])
		value := 0
		switch {
		case strings.HasPrefix(stem, "перв"):
			value = 1
		case strings.HasPrefix(stem, "втор"):
			value = 2
		case strings.HasPrefix(stem, "трет"):
			value = 3
		case strings.HasPrefix(stem, "четв"):
			value = 4
		case strings.HasPrefix(stem, "пят"):
			value = 5
		case strings.HasPrefix(stem, "шест"):
			value = 6
		case strings.HasPrefix(stem, "седьм"):
			value = 7
		case strings.HasPrefix(stem, "восьм"):
			value = 8
		case strings.HasPrefix(stem, "девят"):
			value = 9
		case strings.HasPrefix(stem, "десят"):
			value = 10
		}
		senuAddSeason(set, value)
	}
	return senuSortedSeasons(set)
}

func senuKindEpisodes(typeText string) (string, int) {
	kindText := strings.ToLower(strings.TrimSpace(typeText))
	kind := ""
	switch {
	case strings.HasPrefix(kindText, "фильм"), strings.HasPrefix(kindText, "film"), strings.HasPrefix(kindText, "movie"):
		kind = "movie"
	case strings.HasPrefix(kindText, "сериал"), strings.HasPrefix(kindText, "тв"), strings.HasPrefix(kindText, "tv"),
		strings.HasPrefix(kindText, "ova"), strings.HasPrefix(kindText, "ова"), strings.HasPrefix(kindText, "ona"),
		strings.HasPrefix(kindText, "она"), strings.HasPrefix(kindText, "спешл"), strings.HasPrefix(kindText, "спэшл"),
		strings.HasPrefix(kindText, "special"):
		kind = "series"
	}
	episodes := 0
	for _, m := range senuEpisodeCount.FindAllStringSubmatch(typeText, -1) {
		value, _ := strconv.Atoi(m[1])
		if value > 0 && episodes <= 99999-value {
			episodes += value
		}
	}
	return kind, episodes
}

func senuFirstYear(text string) int {
	if m := senuYearPattern.FindStringSubmatch(text); m != nil {
		year, _ := strconv.Atoi(m[1])
		return year
	}
	return 0
}

func senuParseYear(text string) int {
	return senuFirstYear(text)
}

func senuParsePage(doc *html.Node) senuPage {
	var page senuPage
	titleNode := senuBracketText(doc, func(n *html.Node) bool { return n.Data == "h2" && senuHasClass(n, "article-title") })
	if titleNode != nil {
		page.title = senuText(titleNode)
	}
	subtitleNode := senuBracketText(doc, func(n *html.Node) bool { return n.Data == "h3" && senuHasClass(n, "article-subtitle") })
	if subtitleNode != nil {
		page.subtitle = senuText(subtitleNode)
	}
	content := senuBracketText(doc, func(n *html.Node) bool { return n.Data == "section" && senuHasClass(n, "article-content") })
	if content == nil {
		content = doc
	}
	fields := make(map[string]string)
	var items []*html.Node
	senuCollectElements(content, func(n *html.Node) bool { return n.Data == "li" }, &items)
	for _, li := range items {
		strong := senuBracketText(li, func(n *html.Node) bool { return n.Data == "strong" })
		code := senuBracketText(li, func(n *html.Node) bool { return n.Data == "code" })
		if strong == nil || code == nil {
			continue
		}
		key := strings.ToLower(strings.TrimSpace(senuText(strong)))
		key = strings.TrimSuffix(key, ":")
		if _, exists := fields[key]; !exists {
			fields[key] = senuText(code)
		}
	}
	typeText := fields["тип"]
	page.kind, page.episodes = senuKindEpisodes(typeText)
	page.year = senuFirstYear(fields["даты выпуска"])
	if page.year == 0 {
		if published := senuBracketText(doc, func(n *html.Node) bool {
			return n.Data == "time" && senuHasClass(n, "article-time--published")
		}); published != nil {
			page.year = senuParseYear(senuText(published))
		}
	}
	page.voices = strings.TrimSpace(fields["роли озвучивали"])
	if page.kind == "series" {
		page.seasons = senuPageSeasons(page.title, page.subtitle)
		if len(page.seasons) == 0 {
			page.seasons = []int{1}
		}
	}
	page.names = make(map[string]bool)
	for _, raw := range []string{page.title, page.subtitle, fields["альтернативные названия"]} {
		for _, key := range senuAliasKeys(raw) {
			page.names[key] = true
		}
	}
	contentText := words(senuText(content))
	page.subtitleOnly = senuSubtitleOnlyText.MatchString(contentText)

	var anchors []*html.Node
	senuCollectElements(content, func(n *html.Node) bool { return n.Data == "a" }, &anchors)
	seen := make(map[string]bool)
	for _, a := range anchors {
		href := attr(a, "href")
		if !senuMediaPath.MatchString(href) || seen[href] {
			continue
		}
		seen[href] = true
		context := a.Parent
		for up := a.Parent; up != nil && up != content; up = up.Parent {
			if up.Type == html.ElementNode && up.Data == "li" {
				context = up
				break
			}
		}
		text := senuText(context)
		if text == "" {
			text = senuText(a)
		}
		page.torrents = append(page.torrents, senuTorrentLink{path: href, text: text})
	}
	if len(page.torrents) > 1 {
		slices.SortStableFunc(page.torrents, func(a, b senuTorrentLink) int {
			ha, _ := (release{Title: a.text}).format()
			hb, _ := (release{Title: b.text}).format()
			return senuHeightRank(ha) - senuHeightRank(hb)
		})
	}
	if len(page.torrents) > senuMaxTorrents {
		page.torrents = page.torrents[:senuMaxTorrents]
	}
	return page
}

func senuHeightRank(height int) int {
	switch height {
	case 1080:
		return 0
	case 2160:
		return 10
	case 720:
		return 20
	default:
		return 30
	}
}

func (p senuPage) voiced() bool {
	if p.subtitleOnly {
		return false
	}
	v := words(p.voices)
	if v == "" || subtitles.MatchString(v) || v == "нет" || v == "отсутствует" || strings.Contains(v, "без озвучки") {
		return false
	}
	return true
}

func (p senuPage) namesMatch(q Query) bool {
	if !senuKeysMatch(p.names, q.Title) {
		return false
	}
	return senuKeysMatch(p.names, q.Original)
}

func (p senuPage) matches(q Query) bool {
	if p.kind == "" || !p.voiced() || p.year <= 0 || q.Year <= 0 || p.year != q.Year || !p.namesMatch(q) {
		return false
	}
	if q.Season == 0 && q.Episode == 0 {
		return p.kind == "movie"
	}
	if p.kind == "movie" || q.Season <= 0 || !slices.Contains(p.seasons, q.Season) {
		return false
	}
	return p.episodes == 0 || q.Episode <= p.episodes
}

func senuFetchPage(ctx context.Context, site senuSite, path string) (senuPage, error) {
	if !senuPagePathRe.MatchString(path) || strings.Contains(path, "..") {
		return senuPage{}, errInvalid
	}
	resp, err := senuGet(ctx, site.origin+path, "text/html")
	if err != nil {
		return senuPage{}, err
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		return senuPage{}, errCatalog
	}
	if resp.ContentLength > senuPageLimit {
		return senuPage{}, errFormat
	}
	limited := &io.LimitedReader{R: resp.Body, N: senuPageLimit + 1}
	doc, err := html.Parse(limited)
	if err != nil || limited.N == 0 {
		return senuPage{}, errFormat
	}
	if ctx.Err() != nil {
		return senuPage{}, ctx.Err()
	}
	return senuParsePage(doc), nil
}

type senuTorrent struct {
	Hash  string
	Paths []string
	Sizes []int64
	Bytes int64
}

func senuSafePath(name string) bool {
	if name == "" || len(name) > 4096 || strings.ContainsRune(name, 0) || strings.HasPrefix(name, "/") {
		return false
	}
	for _, part := range strings.Split(name, "/") {
		if part == "" || part == "." || part == ".." {
			return false
		}
	}
	return true
}

func senuParseTorrent(data []byte) (senuTorrent, error) {
	// Decode only the info dictionary. Announce, announce-list, nodes and
	// web seeds are deliberately ignored and never stored.
	var wrapper struct {
		Info bencode.Bytes `bencode:"info"`
	}
	if len(data) == 0 || bencode.Unmarshal(data, &wrapper) != nil || len(wrapper.Info) == 0 {
		return senuTorrent{}, errFormat
	}
	mi := metainfo.MetaInfo{InfoBytes: wrapper.Info}
	info, err := mi.UnmarshalInfo()
	if err != nil {
		return senuTorrent{}, errFormat
	}
	if info.Private != nil && *info.Private {
		return senuTorrent{}, errSenuPrivate
	}
	hash := mi.HashInfoBytes().HexString()
	if hashOf(hash) == "" {
		return senuTorrent{}, errFormat
	}
	files := info.UpvertedFiles()
	if len(files) == 0 || len(files) > senuMaxFiles {
		return senuTorrent{}, errFormat
	}
	out := senuTorrent{Hash: hash}
	for _, file := range files {
		if file.Length < 0 || file.Length > math.MaxInt64-out.Bytes {
			return senuTorrent{}, errFormat
		}
		name := strings.ReplaceAll(file.DisplayPath(&info), "\\", "/")
		if !senuSafePath(name) {
			return senuTorrent{}, errFormat
		}
		out.Paths = append(out.Paths, name)
		out.Sizes = append(out.Sizes, file.Length)
		out.Bytes += file.Length
	}
	if out.Bytes <= 0 {
		return senuTorrent{}, errFormat
	}
	return out, nil
}

func senuFetchTorrent(ctx context.Context, site senuSite, path string) ([]byte, error) {
	if !senuMediaPath.MatchString(path) {
		return nil, errInvalid
	}
	resp, err := senuGet(ctx, site.origin+path, "application/x-bittorrent")
	if err != nil {
		return nil, err
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		return nil, errCatalog
	}
	if resp.ContentLength > senuTorrentLimit {
		return nil, errFormat
	}
	data, err := io.ReadAll(io.LimitReader(resp.Body, senuTorrentLimit+1))
	if err != nil {
		if ctx.Err() != nil {
			return nil, ctx.Err()
		}
		return nil, errCatalog
	}
	if len(data) > senuTorrentLimit || ctx.Err() != nil {
		if ctx.Err() != nil {
			return nil, ctx.Err()
		}
		return nil, errFormat
	}
	return data, nil
}

func senuRowFormat(text string, paths []string) (int, string) {
	height, codec := (release{Title: text}).format()
	if height != 0 && codec != "" {
		return height, codec
	}
	sample := text
	for i, name := range paths {
		if i >= 4 || len(sample)+len(name) > 8192 {
			break
		}
		sample += " " + name
	}
	otherHeight, otherCodec := (release{Title: sample}).format()
	if height == 0 {
		height = otherHeight
	}
	if codec == "" {
		codec = otherCodec
	}
	return height, codec
}

func senuCollectPage(ctx context.Context, site senuSite, page senuPage, q Query) ([]Result, error) {
	var rows []Result
	var firstErr error
	firstSeason, lastSeason, firstEpisode, lastEpisode := 0, 0, 0, 0
	if page.kind != "movie" {
		firstSeason = slices.Min(page.seasons)
		lastSeason = slices.Max(page.seasons)
		firstEpisode, lastEpisode = 1, page.episodes
		if lastEpisode < 1 {
			lastEpisode = 1
		}
	}
	for _, link := range page.torrents {
		if ctx.Err() != nil {
			return rows, ctx.Err()
		}
		data, err := senuFetchTorrent(ctx, site, link.path)
		if err != nil {
			if ctx.Err() != nil {
				return rows, ctx.Err()
			}
			if firstErr == nil {
				firstErr = err
			}
			continue
		}
		torrent, err := senuParseTorrent(data)
		if err != nil {
			if errors.Is(err, errSenuPrivate) {
				continue
			}
			if firstErr == nil {
				firstErr = err
			}
			continue
		}
		row := Result{
			ID: ReleaseID(torrent.Hash, q), Hash: torrent.Hash, Title: q.Title, Provider: "SENU",
			Audio: "Русская озвучка", Studios: []string{"SENU"}, Seeds: -1, Bytes: torrent.Bytes,
			FirstSeason: firstSeason, LastSeason: lastSeason, FirstEpisode: firstEpisode, LastEpisode: lastEpisode,
		}
		row.Height, row.Codec = senuRowFormat(link.text, torrent.Paths)
		if _, err := Select(torrent.Paths, torrent.Sizes, q, row); err != nil {
			continue
		}
		rows = append(rows, row)
	}
	return rows, firstErr
}

func senuSearch(ctx context.Context, origin string, q Query) ([]Result, error) {
	q.Title = strings.TrimSpace(q.Title)
	q.Original = strings.TrimSpace(q.Original)
	if !q.valid() {
		return nil, errInvalid
	}
	if ctx.Err() != nil {
		return nil, ctx.Err()
	}
	site, err := senuParseOrigin(origin)
	if err != nil {
		return nil, err
	}
	entries, err := senuLoadIndex(ctx, site)
	if err != nil {
		return nil, err
	}
	candidates := senuCandidates(site, entries, q)
	if len(candidates) == 0 {
		return nil, nil
	}
	var results []Result
	var firstErr error
	for _, candidate := range candidates {
		if ctx.Err() != nil {
			return nil, ctx.Err()
		}
		page, err := senuFetchPage(ctx, site, candidate.path)
		if err != nil {
			if ctx.Err() != nil {
				return nil, ctx.Err()
			}
			if firstErr == nil {
				firstErr = err
			}
			continue
		}
		if !page.matches(q) {
			continue
		}
		rows, err := senuCollectPage(ctx, site, page, q)
		results = append(results, rows...)
		if err != nil {
			if ctx.Err() != nil {
				return nil, ctx.Err()
			}
			if firstErr == nil {
				firstErr = err
			}
		}
	}
	if len(results) == 0 {
		if firstErr != nil {
			return nil, firstErr
		}
		return nil, nil
	}
	unique := make(map[string]Result)
	for _, row := range results {
		prior, ok := unique[row.Hash]
		if !ok || compare(row, prior, q.Chiq) < 0 {
			unique[row.Hash] = row
		}
	}
	rows := make([]Result, 0, len(unique))
	for _, row := range unique {
		rows = append(rows, row)
	}
	slices.SortFunc(rows, func(a, b Result) int { return compare(a, b, q.Chiq) })
	return rows, nil
}
