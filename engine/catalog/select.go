package catalog

import (
	"errors"
	"path"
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
	seasonFirst  = regexp.MustCompile(`(?:сезон[ыа]?|seasons?)\s*([0-9]+)`)
	seasonAfter  = regexp.MustCompile(`(^|[ ,])(\d{1,3})\s+(?:сезон(?:а|ов)?|seasons?)`)
	episodeAfter = regexp.MustCompile(`(^|[ ,])(\d+)\s+(?:сери[ияй]|эпизод[ыа]?)`)
	episodeFirst = regexp.MustCompile(`(?:сери[ияй]|эпизод[ыа]?|episodes?)\s*(\d+)`)
	pair         = regexp.MustCompile(`(^|[ ,])(\d{1,2})[xх](\d{1,3})(?:$|[ ,])`)
	sequence     = regexp.MustCompile(`(?:^|[\s,-])s\s*(\d+)(?:\s*-\s*s?(\d+))?(?:[\s,-]*e\s*(\d+)(?:\s*-\s*e?(\d+))?)?(?:$|[^0-9a-z])`)
	episodeOnly  = regexp.MustCompile(`(?:^|[ ,])e\s*(\d+)(?:$|[ ,\-])`)
	episodeSpan  = regexp.MustCompile(`(?:^|[ ,])e\s*(\d+)(?:\s*-\s*e?(\d+))?(?:$|[ ,])`)
	yearPattern  = regexp.MustCompile(`(?:18|19|20)\d{2}`)
	partBreak    = regexp.MustCompile(`[/|]`)
	titleTail    = regexp.MustCompile(`^(?:s\d+(?:e\d+)?|e\d+|(?:18|19|20)\d{2}|сезон[ыа]?|seasons?|\d{1,2}[xх]\d+|\d{1,3} сезон)(?:$| )`)
	serialLabel  = regexp.MustCompile(`(?:^| )(?:сезон[ыа]?|сериал|серии|серия|e\d+|season)(?:$| )`)
)

func parseRange(s string) episodeRange {
	s = episodeChars.Replace(strings.ToLower(s))
	s = seasonAfter.ReplaceAllString(s, "${1}s$2")
	s = seasonFirst.ReplaceAllString(s, "s$1")
	s = episodeAfter.ReplaceAllString(s, "${1}e$2")
	s = episodeFirst.ReplaceAllString(s, "e$1")
	s = pair.ReplaceAllString(s, "${1}s${2}e$3 ")
	m := sequence.FindStringSubmatch(s)
	if m == nil {
		return episodeRange{}
	}
	n := func(i int) int { v, _ := strconv.Atoi(m[i]); return v }
	out := episodeRange{n(1), n(2), n(3), n(4)}
	if out.last == 0 {
		out.last = out.first
	}
	if out.end == 0 {
		out.end = out.start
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
	pack := parseRange(r.Title)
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
	extra        = regexp.MustCompile(`(?:^| )(?:трейлер|sample|сэмпл|trailer|extras?|бонус|образец)(?: |$)`)
	numberPrefix = regexp.MustCompile(`^(?:(?:e|серия|эпизод|episode)\s*)?(\d{1,3})(?:$| )`)
)

func fileEpisode(name string, q Query, pack episodeRange, single bool) bool {
	base := strings.TrimSuffix(path.Base(name), path.Ext(name))
	if q.Anime && animeExtra.MatchString(words(name)) {
		return false
	}
	folder := parseRange(path.Dir(name))
	if folder.first != 0 && !folder.includes(q) {
		return false
	}
	if own := parseRange(base); own.first != 0 {
		return own.first == q.Season && own.first == own.last && own.start == q.Episode && own.start == own.end
	}
	if folder.first != 0 {
		pack = folder
	}
	if pack.first != q.Season || pack.last != q.Season {
		return false
	}
	if q.Anime {
		if n := animeNumber(base, q); n != 0 {
			return n == q.Episode
		}
	}
	normalized := words(base)
	m := numberPrefix.FindStringSubmatch(normalized)
	if m == nil {
		m = episodeOnly.FindStringSubmatch(normalized)
	}
	if m != nil {
		n, _ := strconv.Atoi(m[1])
		return n == q.Episode
	}
	return single && pack.start == q.Episode && pack.end == q.Episode
}

// Select returns a zero-based file index. Never guess from file order.
func Select(paths []string, sizes []int64, q Query, row Result) (int, error) {
	if len(paths) != len(sizes) || !q.valid() {
		return -1, errSelection
	}
	var files []int
	for i, name := range paths {
		if sizes[i] > 0 && videoExt.MatchString(name) && !extra.MatchString(words(name)) {
			files = append(files, i)
		}
	}
	chosen := -1
	pack := episodeRange{row.FirstSeason, row.LastSeason, row.FirstEpisode, row.LastEpisode}
	for _, i := range files {
		name := strings.ReplaceAll(paths[i], "\\", "/")
		if q.Season == 0 && parseRange(name).first != 0 {
			return -1, errSelection
		}
		if q.Season > 0 && !fileEpisode(name, q, pack, len(files) == 1) {
			continue
		}
		if chosen >= 0 {
			return -1, errSelection
		}
		chosen = i
	}
	if chosen < 0 {
		return -1, errSelection
	}
	return chosen, nil
}
