package catalog

import (
	"errors"
	"regexp"
	"slices"
	"strconv"
	"strings"
	"unicode"
)

func words(s string) string {
	parts := strings.FieldsFunc(strings.ToLower(s), func(c rune) bool {
		return !unicode.IsLetter(c) && !unicode.IsDigit(c)
	})
	return strings.ReplaceAll(strings.Join(parts, " "), "ё", "е")
}

type episodeRange struct{ first, last, start, end int }

var (
	episodeChars = strings.NewReplacer("_", " ", ":", " ", ".", " ", "(", " ", ")", " ", "[", " ", "]", " ", "/", " ", "\\", " ", "–", "-", "—", "-")
	episodeFirst = regexp.MustCompile(`(?:сери[ияй]|эпизод[ыа]?|episodes?)\s*(\d+)`)
	episodeSpan  = regexp.MustCompile(`(?:^|[ ,])e\s*(\d+)(?:\s*-\s*e?(\d+))?(?:$|[ ,])`)
	yearPattern  = regexp.MustCompile(`(?:18|19|20)\d{2}`)
	partBreak    = regexp.MustCompile(`[/|]`)
	titleTail    = regexp.MustCompile(`^(?:s\d+(?:e\d+)?|e\d+|ep\s*\d+(?:v\d+)?|episode\s*\d+|(?:18|19|20)\d{2}|сезон[ыа]?|seasons?|\d{1,2}[xх]\d+|\d{1,3} сезон)(?:$| )`)
	serialLabel  = regexp.MustCompile(`(?:^| )(?:сезон[ыа]?|сериал|серии|серия|e\d+|ep\s*\d+|episode\s*\d+|season)(?:$| )`)
)

func parseRange(s string) episodeRange {
	all := parseTextMarks(s)
	if all.conflict || !all.seasonKnown {
		return episodeRange{}
	}
	out := episodeRange{first: all.seasonFirst, last: all.seasonLast}
	if all.episodeKnown {
		out.start, out.end = all.episodeFirst, all.episodeLast
	}
	return out
}

func (r episodeRange) includes(q Query) bool {
	return r.first > 0 && r.first <= q.Season && q.Season <= r.last && (r.start == 0 || r.start <= q.Episode && q.Episode <= r.end)
}

func (r release) matchesTitle(q Query) (episodeRange, bool) {
	expected := []string{words(q.Title), words(q.Original)}
	matches := false
	for _, part := range partBreak.Split(r.Title, -1) {
		value := words(part)
		for _, target := range expected {
			if target == "" {
				continue
			}
			if value == target || strings.HasPrefix(value, target+" ") && (titleTail.MatchString(value[len(target)+1:]) || q.Anime && animeTail.MatchString(value[len(target)+1:])) {
				matches = true
			}
		}
	}
	if !matches {
		for _, name := range []string{words(r.Info.Name), words(r.Info.OriginalName)} {
			if name != "" && slices.Contains(expected, name) {
				matches = true
			}
		}
	}
	if !matches {
		return episodeRange{}, false
	}
	if q.Year != 0 {
		year := r.Info.Year
		raw := strings.ToLower(r.Title)
		for _, i := range yearPattern.FindAllStringIndex(raw, -1) {
			s := raw[i[0]:i[1]]
			if i[0] > 0 && raw[i[0]-1] >= '0' && raw[i[0]-1] <= '9' {
				continue
			}
			tail := strings.TrimLeft(raw[i[1]:], " ")
			if s == "1920" && (strings.HasPrefix(tail, "x") || strings.HasPrefix(tail, "х") || strings.HasPrefix(tail, "×")) ||
				i[1] < len(raw) && raw[i[1]] >= '0' && raw[i[1]] <= '9' {
				continue
			}
			if strings.Contains(q.Title, s) || strings.Contains(q.Original, s) {
				continue
			}
			year, _ = strconv.Atoi(s)
			break
		}
		// Later seasons can carry a different date. Require a matching series year from the index.
		if year != q.Year && !(q.Season > 1 && r.Info.Year == q.Year && year > q.Year) {
			return episodeRange{}, false
		}
	}
	all := parseTextMarks(r.Title)
	pack := episodeRange{}
	if all.seasonKnown {
		pack.first, pack.last = all.seasonFirst, all.seasonLast
	}
	if all.episodeKnown {
		pack.start, pack.end = all.episodeFirst, all.episodeLast
	}
	if q.Season == 0 {
		return pack, pack.first == 0 && len(r.Info.Seasons) == 0 && !serialLabel.MatchString(words(r.Title))
	}
	if len(r.Info.Seasons) > 0 {
		if !slices.Contains(r.Info.Seasons, q.Season) {
			return pack, false
		}
		if pack.first == 0 {
			pack.first = slices.Min(r.Info.Seasons)
			pack.last = slices.Max(r.Info.Seasons)
			// A season supplied by the catalog must not mask a conflicting episode in the title.
			if pack.start == 0 {
				title := episodeChars.Replace(strings.ToLower(r.Title))
				if span := episodeSpan.FindStringSubmatch(episodeFirst.ReplaceAllString(title, "e$1")); span != nil {
					pack.start, _ = strconv.Atoi(span[1])
					pack.end = pack.start
					if span[2] != "" {
						pack.end, _ = strconv.Atoi(span[2])
					}
				}
			}
		}
	}
	if q.Anime {
		if pack.first == 0 && q.Season == 1 {
			pack.first, pack.last = 1, 1
		}
		if pack.start == 0 {
			pack.start, pack.end = animeSpan(r.Title)
		}
		if pack.start == 0 && len(r.Info.Seasons) == 0 && parseRange(r.Title).first == 0 {
			return pack, false
		}
	}
	return pack, pack.includes(q)
}

var (
	errSelection = errors.New("нет однозначного видеофайла")
	videoExt     = regexp.MustCompile(`(?i)\.(?:mkv|mp4|avi|m4v|webm|mov|ts|m2ts|mpg|mpeg)$`)
)

// Select returns a zero-based file index. Never guess from file order.
func Select(paths []string, sizes []int64, q Query, row Result) (int, error) {
	if len(paths) != len(sizes) || !q.valid() {
		return -1, errSelection
	}
	var files []int
	for i, name := range paths {
		if validVideoFile(name, sizes[i], q) {
			files = append(files, i)
		}
	}
	chosen := -1
	for _, i := range files {
		name := strings.ReplaceAll(paths[i], "\\", "/")
		decision := classifyVideo(name, q, row)
		if decision.state == videoReject {
			continue
		}
		matched := false
		if q.Season == 0 {
			matched = true
		} else if decision.state == videoMatch {
			matched = true
		} else if decision.state == videoUnrecognized && len(files) == 1 && !decision.marked &&
			row.FirstSeason == q.Season && row.LastSeason == q.Season &&
			row.FirstEpisode == q.Episode && row.LastEpisode == q.Episode {
			matched = true
		}
		if matched {
			if chosen >= 0 {
				return -1, errSelection
			}
			chosen = i
		}
	}
	if chosen < 0 {
		return -1, errSelection
	}
	return chosen, nil
}

// VideoCandidates returns zero-based indices of safe, non-bonus video files
// that may be offered for manual selection when Select finds no unique match.
// Unrecognized files stay available, while explicit foreign seasons/episodes
// and conflicting markers are excluded.
func VideoCandidates(paths []string, sizes []int64, q Query, row Result) []int {
	if len(paths) != len(sizes) || !q.valid() {
		return nil
	}
	var out []int
	for i, name := range paths {
		if !validVideoFile(name, sizes[i], q) {
			continue
		}
		normalized := strings.ReplaceAll(name, "\\", "/")
		if classifyVideo(normalized, q, row).state == videoReject {
			continue
		}
		out = append(out, i)
	}
	return out
}
