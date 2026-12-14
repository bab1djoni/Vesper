package catalog

import (
	"context"
	"io"
	"net/http"
	"net/url"
	"regexp"
	"slices"
	"strconv"
	"strings"
	"time"

	"golang.org/x/net/html"
	"golang.org/x/text/encoding/charmap"
)

// Use the public search pages, never a tracker URL from an index response.
// Only the hash is retained from a magnet. No peer connections during search.
type site struct{ name, origin string }

var sites = []site{
	{"RuTor", "https://rutor.info"},
	{"MegaPeer", "https://megapeer.vip"},
	{"The Pirate Bay", "https://thepiratebay10.xyz"},
}

func (s site) searchURL(q Query) string {
	switch s.name {
	case "RuTor":
		return s.origin + "/search/0/0/100/0/" + url.PathEscape(q.Title)
	case "MegaPeer":
		title, err := charmap.Windows1251.NewEncoder().String(q.Title)
		if err != nil {
			title = q.Original
		}
		if title == "" {
			return ""
		}
		return s.origin + "/browse.php?search=" + url.QueryEscape(title)
	case "The Pirate Bay":
		title := q.Original
		if title == "" {
			title = q.Title
		}
		return s.origin + "/search/" + url.PathEscape(title) + "/0/99/0"
	}
	return ""
}

var (
	releasePath = regexp.MustCompile(`^/torrent/[0-9]{1,14}(/[\p{L}\p{N}_.~-]+)?/?$`)
	sizeText    = regexp.MustCompile(`(?i)^(\d+(?:[.,]\d+)?)\s*([kmgt])i?b$`)
	audioLine   = regexp.MustCompile(`(?i)^(?:перевод|аудио(?:дорожка)?|звук|озвучка|audio(?: track)?|spoken language(?:s|\(s\))?)\s*(?:#?\d+)?\s*:\s*(.+)$`)
)

func (s site) detailURL(ref string) string {
	u, err := url.Parse(ref)
	if err != nil || u.User != nil || u.RawQuery != "" || u.Fragment != "" || u.ForceQuery || u.Opaque != "" ||
		(u.Host != "" || u.Scheme != "") && u.Scheme+"://"+u.Host != s.origin ||
		len(u.Path) > 1024 || !releasePath.MatchString(u.Path) || strings.Contains(u.Path, "/..") || strings.Contains(u.Path, "/.") {
		return ""
	}
	return s.origin + (&url.URL{Path: u.Path}).EscapedPath()
}

func (s site) page(ctx context.Context, uri string) (*html.Node, error) {
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, uri, nil)
	if err != nil {
		return nil, errInvalid
	}
	req.Header.Set("User-Agent", "Vesper/1.7")
	req.Header.Set("Accept", "text/html")
	response, err := client.Do(req)
	if err != nil {
		return nil, errCatalog
	}
	defer response.Body.Close()
	if response.StatusCode != 200 && !(s.name == "MegaPeer" && response.StatusCode == 404) {
		return nil, errCatalog
	}
	limited := &io.LimitedReader{R: response.Body, N: (1 << 20) + 1}
	var body io.Reader = limited
	if s.name == "MegaPeer" {
		body = charmap.Windows1251.NewDecoder().Reader(body)
	}
	doc, err := html.Parse(body)
	if err != nil || limited.N == 0 || ctx.Err() != nil {
		return nil, errFormat
	}
	return doc, nil
}

func attr(n *html.Node, k string) string {
	for _, a := range n.Attr {
		if a.Key == k {
			return a.Val
		}
	}
	return ""
}
func visible(n *html.Node) string {
	var b strings.Builder
	for child := range n.Descendants() {
		if child.Type == html.TextNode && child.Parent.Data != "script" && child.Parent.Data != "style" {
			b.WriteString(child.Data)
			b.WriteByte(' ')
		} else if child.Type == html.ElementNode {
			switch child.Data {
			case "br", "p", "div", "tr", "li":
				b.WriteByte('\n')
			}
		}
	}
	return strings.TrimSpace(b.String())
}
func parseSize(s string) float64 {
	parts := sizeText.FindStringSubmatch(strings.Join(strings.Fields(s), " "))
	if parts == nil {
		return 0
	}
	number, _ := strconv.ParseFloat(strings.Replace(parts[1], ",", ".", 1), 64)
	power := strings.Index("kmgt", strings.ToLower(parts[2])) + 1
	return number * float64(int64(1)<<(10*power))
}

type listing struct {
	release
	page string
}

func (s site) parseRow(tr *html.Node) listing {
	row := listing{release: release{Tracker: s.name}}
	var cells []*html.Node
	for n := range tr.Descendants() {
		if n.Type != html.ElementNode {
			continue
		}
		switch n.Data {
		case "a":
			href := attr(n, "href")
			if strings.HasPrefix(href, "magnet:?") {
				row.MagnetURI = href
			} else if detail := s.detailURL(href); detail != "" && row.page == "" {
				row.Title = strings.Join(strings.Fields(visible(n)), " ")
				row.page = detail
			}
		case "td":
			if n.Parent == tr {
				cells = append(cells, n)
				if size := parseSize(visible(n)); size > 0 {
					row.Size = size
				}
			}
		case "font", "span":
			if attr(n, "class") == "green" || attr(n, "color") == "#008000" {
				if v, err := strconv.Atoi(visible(n)); err == nil {
					row.Seeders = &v
				}
			}
		}
	}
	if s.name == "The Pirate Bay" && len(cells) > 2 {
		if v, err := strconv.Atoi(visible(cells[len(cells)-2])); err == nil {
			row.Seeders = &v
		}
	}
	return row
}

func (s site) listings(doc *html.Node, q Query) ([]listing, error) {
	for table := range doc.Descendants() {
		id := attr(table, "id")
		if id != "index" && id != "searchResult" {
			continue
		}
		var rows []listing
		for tr := range table.Descendants() {
			if tr.Type != html.ElementNode || tr.Data != "tr" {
				continue
			}
			row := s.parseRow(tr)
			if row.page == "" || len(row.Title) > 4096 {
				continue
			}
			if _, ok := row.matchesTitle(q); ok {
				rows = append(rows, row)
			}
			if len(rows) >= 100 {
				break
			}
		}
		return rows, nil
	}
	message := strings.ToLower(visible(doc))
	if strings.Contains(message, "ничего не найдено") || strings.Contains(message, "no hits") || strings.Contains(message, "поиск не дал результатов") {
		return nil, nil
	}
	return nil, errFormat
}

// Only read declared audio fields in the release description. Comments,
// recommendations and subtitles are not evidence of a Russian soundtrack.
func (s site) details(doc *html.Node, row listing) (release, bool) {
	r := row.release
	for n := range doc.Descendants() {
		if n.Type != html.ElementNode {
			continue
		}
		if attr(n, "id") == "index" {
			break
		} // related torrents
		if n.Data == "a" && strings.HasPrefix(attr(n, "href"), "magnet:?") {
			hash := (release{MagnetURI: attr(n, "href")}).hash()
			if hash == "" || r.MagnetURI != "" && r.hash() != hash {
				return release{}, false
			}
			r.InfoHash = hash
			break
		}
	}
	if r.hash() == "" {
		return release{}, false
	}
	for n := range doc.Descendants() {
		if attr(n, "id") != "descr" && attr(n, "id") != "details" && !(s.name == "The Pirate Bay" && n.Data == "pre") {
			continue
		}
		for _, line := range strings.Split(visible(n), "\n") {
			m := audioLine.FindStringSubmatch(strings.Join(strings.Fields(line), " "))
			if m != nil && len(m[1]) <= 512 {
				r.Description += "Audio: " + m[1] + "\n"
			}
		}
		break
	}
	return r, true
}

func (s site) find(ctx context.Context, q Query) ([]Result, error) {
	budget := 8 * time.Second
	if q.Anime {
		budget = 4 * time.Second
	}
	ctx, cancel := context.WithTimeout(ctx, budget)
	defer cancel()
	doc, err := s.page(ctx, s.searchURL(q))
	if err != nil {
		return nil, err
	}
	rows, err := s.listings(doc, q)
	if err != nil {
		return nil, err
	}
	var results []Result
	var pending []listing
	for _, row := range rows {
		if result, ok := row.match(q); ok {
			results = append(results, result)
		} else {
			pending = append(pending, row)
		}
	}
	// Keep the number of requests independent of the number of hits.
	seeds := func(r listing) int {
		if r.Seeders == nil {
			return -1
		}
		return *r.Seeders
	}
	slices.SortStableFunc(pending, func(a, b listing) int { return seeds(b) - seeds(a) })
	var failed bool
	for _, row := range pending[:min(2, len(pending))] {
		if ctx.Err() != nil {
			failed = true
			break
		}
		detail, err := s.page(ctx, row.page)
		if err != nil {
			failed = true
			continue
		}
		r, ok := s.details(detail, row)
		if !ok {
			continue
		}
		if result, ok := r.match(q); ok {
			results = append(results, result)
		}
	}
	if failed && len(results) == 0 {
		return nil, errCatalog
	}
	return results, nil
}
