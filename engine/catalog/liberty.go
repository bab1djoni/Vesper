package catalog

import (
	"context"
	"encoding/json"
	"io"
	"net/http"
	"net/url"
	"regexp"
	"strconv"
	"strings"
)

const libertyAPI = "https://aniliberty.top/api/v1"

type libertyValue struct{ Value string }
type libertyCard struct {
	ID, Year  int
	Type      libertyValue
	Shikimori struct{ ID int }
	Geo       *bool `json:"is_blocked_by_geo"`
	Copyright *bool `json:"is_blocked_by_copyrights"`
}

type libertyTorrent struct {
	Hash, Magnet, Description, Label string
	Quality, Codec                   libertyValue
	Size                             int64
	Seeders                          *int
	Release                          *libertyCard
}
type libertyDetail struct {
	libertyCard
	Members  []struct{ Role libertyValue }
	Episodes []struct {
		Ordinal   float64
		ReleaseID int `json:"release_id"`
	}
	Torrents []libertyTorrent
}

func (card libertyCard) matches(q Query) bool {
	if !q.Anime || card.ID <= 0 || q.Year <= 0 || q.Year != card.Year || card.Geo == nil || *card.Geo || card.Copyright == nil || *card.Copyright {
		return false
	}
	if q.Liberty > 0 {
		if q.Liberty != card.ID || q.Shiki > 0 && card.Shikimori.ID > 0 && card.Shikimori.ID != q.Shiki {
			return false
		}
	} else if q.Shiki <= 0 || q.Shiki != card.Shikimori.ID {
		return false
	}
	switch strings.ToUpper(card.Type.Value) {
	case "MOVIE", "FILM":
		return q.Season == 0 && q.Episode == 0
	case "TV", "ONA", "OVA", "SPECIAL", "WEB", "TV_SPECIAL":
		return q.Season > 0 && q.Episode > 0
	}
	return false
}

func libertyGet(ctx context.Context, uri string, v any) error {
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, uri, nil)
	if err != nil {
		return errInvalid
	}
	req.Header.Set("Accept", "application/json")
	req.Header.Set("User-Agent", "Vesper/1.8.1")
	resp, err := client.Do(req)
	if err != nil {
		return errCatalog
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		return errCatalog
	}
	data, err := io.ReadAll(io.LimitReader(resp.Body, maxResponse+1))
	if err != nil || len(data) > maxResponse || json.Unmarshal(data, v) != nil {
		return errFormat
	}
	return nil
}

func libertySearch(ctx context.Context, origin string, q Query) ([]Result, error) {
	id := q.Liberty
	if id <= 0 {
		var options []libertyCard
		term := q.Title
		if q.Original != "" {
			term = q.Original
		}
		if err := libertyGet(ctx, origin+"/app/search/releases?query="+url.QueryEscape(term), &options); err != nil {
			return nil, err
		}
		if options == nil {
			return nil, errFormat
		}
		for _, card := range options {
			if !card.matches(q) {
				continue
			}
			if id > 0 && id != card.ID {
				return nil, nil
			}
			id = card.ID
		}
		if id <= 0 {
			return nil, nil
		}
	}
	var detail libertyDetail
	if err := libertyGet(ctx, origin+"/anime/releases/"+strconv.Itoa(id), &detail); err != nil {
		return nil, err
	}
	if detail.ID <= 0 {
		return nil, errFormat
	}
	if detail.ID != id || !detail.matches(q) {
		return nil, nil
	}
	return detail.results(q), nil
}

var libertyRange = regexp.MustCompile(`^\s*(\d{1,5})(?:\s*[-–—]\s*(\d{1,5}))?\s*$`)

func (d libertyDetail) results(q Query) []Result {
	voiced := false
	for _, m := range d.Members {
		if m.Role.Value == "voicing" {
			voiced = true
			break
		}
	}
	if !voiced {
		return nil
	}
	if q.Episode > 0 {
		found := false
		for _, e := range d.Episodes {
			if e.Ordinal == float64(q.Episode) && (e.ReleaseID == 0 || e.ReleaseID == d.ID) {
				found = true
				break
			}
		}
		if !found {
			return nil
		}
	}
	var rows []Result
	for _, t := range d.Torrents {
		if t.Release != nil && (t.Release.ID != d.ID || t.Release.Geo != nil && *t.Release.Geo || t.Release.Copyright != nil && *t.Release.Copyright) {
			continue
		}
		hash := hashOf(t.Hash)
		if len(t.Hash) != 40 || hash == "" || t.Magnet != "" && (release{MagnetURI: t.Magnet}).hash() != hash {
			continue
		}
		if subtitles.MatchString(words(t.Label)) || foreignLabel.MatchString(words(t.Label)) {
			continue
		}
		row := Result{ID: ReleaseID(hash, q), Hash: hash, Title: q.Title, Provider: "AniLiberty", Studios: []string{"AniLiberty"}, Audio: "Русская озвучка", Bytes: max(0, t.Size), Seeds: -1}
		if q.Episode > 0 {
			m := libertyRange.FindStringSubmatch(t.Description)
			if m == nil {
				continue
			}
			first, _ := strconv.Atoi(m[1])
			last := first
			if m[2] != "" {
				last, _ = strconv.Atoi(m[2])
			}
			if first < 1 || first > q.Episode || last < q.Episode {
				continue
			}
			row.FirstSeason, row.LastSeason = q.Season, q.Season
			row.FirstEpisode, row.LastEpisode = first, last
		}
		if t.Seeders != nil && *t.Seeders >= 0 {
			row.Seeds = *t.Seeders
		}
		row.Height, row.Codec = (release{Title: t.Quality.Value + " " + t.Codec.Value + " " + t.Label}).format()
		rows = append(rows, row)
	}
	return rows
}
