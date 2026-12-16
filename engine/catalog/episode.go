package catalog

import (
	"path"
	"regexp"
	"strconv"
	"strings"
	"unicode"
	"unicode/utf8"
)

type textSpan struct{ first, last int }

type markSet struct {
	seasons       []textSpan
	episodes      []textSpan
	episodeStrong bool
}

func (m *markSet) addSeason(first, last int) {
	if first < 0 || last < 0 {
		return
	}
	m.seasons = append(m.seasons, textSpan{first, last})
}

func (m *markSet) addEpisode(first, last int, strong bool) {
	if first < 0 || last < 0 {
		return
	}
	m.episodes = append(m.episodes, textSpan{first, last})
	if strong {
		m.episodeStrong = true
	}
}

type parsedMarks struct {
	seasonKnown   bool
	seasonFirst   int
	seasonLast    int
	episodeKnown  bool
	episodeFirst  int
	episodeLast   int
	episodeStrong bool
	marked        bool
	conflict      bool
}

func (m markSet) resolve() parsedMarks {
	var out parsedMarks
	if len(m.seasons) > 0 {
		out.marked = true
		out.seasonKnown = true
		first, last := m.seasons[0].first, m.seasons[0].last
		for _, s := range m.seasons[1:] {
			if s.first > first {
				first = s.first
			}
			if s.last < last {
				last = s.last
			}
		}
		if first > last {
			out.conflict = true
			out.seasonKnown = false
			return out
		}
		out.seasonFirst, out.seasonLast = first, last
	}
	if len(m.episodes) > 0 {
		out.marked = true
		out.episodeKnown = true
		first, last := m.episodes[0].first, m.episodes[0].last
		if first > last {
			out.conflict = true
			return out
		}
		for _, e := range m.episodes[1:] {
			if e.first != first || e.last != last {
				out.conflict = true
				return out
			}
		}
		out.episodeFirst, out.episodeLast = first, last
		out.episodeStrong = m.episodeStrong
	}
	return out
}

func isResolutionNumber(n int) bool {
	switch n {
	case 240, 360, 480, 540, 576, 720, 1080, 1440, 2160:
		return true
	}
	return false
}

func skipTechnicalNumber(n int, q Query, bare bool) bool {
	if n < 0 || n > 99999 {
		return true
	}
	if q.Episode > 0 && n == q.Episode {
		return false
	}
	if q.Year > 0 && n == q.Year {
		return true
	}
	if n >= 1900 && n <= 2099 {
		return true
	}
	if bare && isResolutionNumber(n) {
		return true
	}
	return false
}

var bonusGlobal = map[string]bool{
	"sample": true, "samples": true, "trailer": true, "trailers": true,
	"teaser": true, "teasers": true, "bonus": true, "bonuses": true,
	"extra": true, "extras": true, "featurette": true, "featurettes": true,
	"preview": true, "previews": true, "pv": true, "recap": true, "recaps": true,
	"promo": true, "promos": true, "menu": true, "menus": true,
	"interview": true, "interviews": true, "making": true,
	"трейлер": true, "трейлеры": true, "сэмпл": true, "сэмплы": true,
	"семпл": true, "семплы": true, "бонус": true, "бонусы": true,
	"образец": true, "образцы": true, "доп": true, "допы": true,
	"рекап": true,
}

var bonusAnime = map[string]bool{
	"op": true, "ops": true, "opening": true, "openings": true,
	"ed": true, "eds": true, "ending": true, "endings": true,
	"ncop": true, "nced": true, "ova": true, "ovas": true,
	"oad": true, "oads": true, "special": true, "specials": true,
	"sp": true, "creditless": true, "textless": true,
	"спешл": true, "спешлы": true, "опенинг": true, "опенинги": true,
	"эндинг": true, "эндинги": true, "заставка": true, "заставки": true,
}

func trimTokenDigits(s string) string {
	for len(s) > 0 {
		r, size := utf8.DecodeLastRuneInString(s)
		if !unicode.IsDigit(r) {
			break
		}
		s = s[:len(s)-size]
	}
	return s
}

func titleTokens(q Query) [][]string {
	var titles [][]string
	for _, raw := range []string{q.Title, q.Original} {
		tokens := strings.Fields(words(raw))
		if len(tokens) > 0 {
			titles = append(titles, tokens)
		}
	}
	return titles
}

func markTitleTokens(tokens, title []string, covered []bool) {
	if len(title) == 0 || len(title) > len(tokens) {
		return
	}
	for i := 0; i+len(title) <= len(tokens); i++ {
		match := true
		for j := range title {
			if tokens[i+j] != title[j] {
				match = false
				break
			}
		}
		if !match {
			continue
		}
		for j := range title {
			covered[i+j] = true
		}
	}
}

func isBonusPath(name string, q Query) bool {
	titles := titleTokens(q)
	normalized := strings.ReplaceAll(name, "\\", "/")
	for _, component := range strings.Split(normalized, "/") {
		tokens := strings.Fields(words(component))
		covered := make([]bool, len(tokens))
		for _, title := range titles {
			markTitleTokens(tokens, title, covered)
		}
		for i, token := range tokens {
			if covered[i] {
				continue
			}
			stem := trimTokenDigits(token)
			if bonusGlobal[token] || bonusGlobal[stem] {
				return true
			}
			if q.Anime && (bonusAnime[token] || bonusAnime[stem]) {
				return true
			}
		}
	}
	return false
}

func safeVideoPath(name string) bool {
	if name == "" || len(name) > 4096 {
		return false
	}
	for _, r := range name {
		if r == 0 || r < 0x20 || r == 0x7f {
			return false
		}
	}
	s := strings.ReplaceAll(name, "\\", "/")
	if s == "" || strings.HasPrefix(s, "/") || strings.Contains(s, "//") {
		return false
	}
	if len(s) >= 2 && s[1] == ':' {
		return false
	}
	for _, part := range strings.Split(s, "/") {
		if part == ".." {
			return false
		}
	}
	return true
}

func validVideoFile(name string, size int64, q Query) bool {
	return size > 0 && safeVideoPath(name) && videoExt.MatchString(name) && !isBonusPath(name, q)
}

var (
	reSeasonAfter   = regexp.MustCompile(`(^|[^0-9\p{L}])(\d{1,3})(?:st|nd|rd|th)?(?:\s*-\s*(?:й|ий|ый|ой))?\s+(?:seasons?|сезон\p{L}*)`)
	reSeasonBefore  = regexp.MustCompile(`(^|[^0-9\p{L}])(?:seasons?|сезон\p{L}*)\s*-?\s*(\d{1,3})`)
	reEpisodeBefore = regexp.MustCompile(`(^|[^0-9\p{L}])(?:episodes?|ep|сери[яий]|эпизод\p{L}*|выпуск\p{L}*)\s*-?\s*(\d{1,5})`)
	reEpisodeAfter  = regexp.MustCompile(`(^|\s)(\d{1,5})(?:v\d+)?\s+(?:сери[яи]|эпизод\p{L}*)`)
	rePair          = regexp.MustCompile(`(^|[^0-9\p{L}])(\d{1,2})\s*[xх]\s*(\d{1,5})`)
	reSE            = regexp.MustCompile(`(?:^|[^0-9\p{L}])s\s*(\d{1,3})\s*-?\s*e(?:p)?\s*(\d{1,5})(?:v\d+)?(?:\s*-\s*e?\s*(\d{1,5})(?:v\d+)?)?`)
	reSDash         = regexp.MustCompile(`(?:^|[^0-9\p{L}])s\s*(\d{1,3})(\s*-\s*)(\d{1,5})(v\d+)?(?:\s*-\s*(\d{1,5})(?:v\d+)?)?`)
	reSeason        = regexp.MustCompile(`(?:^|[^0-9\p{L}])s\s*(\d{1,3})(?:\s*-\s*s?\s*(\d{1,3}))?`)
	reE             = regexp.MustCompile(`(?:^|[^0-9\p{L}])e\s*(\d{1,5})(?:v\d+)?(?:\s*-\s*e?\s*(\d{1,5})(?:v\d+)?)?`)
	reDash          = regexp.MustCompile(`-\s*(\d{1,5})(?:v\d+)?(?:\s*-\s*(\d{1,5})(?:v\d+)?)?`)
	reLeadNum       = regexp.MustCompile(`^(\d{1,5})(?:v\d+)?(?:\s|$)`)
	reBareNum       = regexp.MustCompile(`^(\d{1,5})(?:v\d+)?$`)
	reTagNum        = regexp.MustCompile(`^(\d{1,5})(?:\s*v\d+)?$`)
	reTagRange      = regexp.MustCompile(`^(\d{1,5})(?:\s*v\d+)?\s*-\s*(\d{1,5})(?:\s*v\d+)?$`)
	reFolderNum     = regexp.MustCompile(`^[\[\(]?\s*(\d{1,3})\s*[\]\)]?$`)
	reTechnicalLeft = regexp.MustCompile(`^[0-9]{3,4}[pi]$`)
)

var technicalBeforeDash = map[string]bool{
	"aac": true, "ac": true, "ac3": true, "eac": true, "eac3": true,
	"dts": true, "flac": true, "mp3": true, "opus": true, "vorbis": true,
	"hevc": true, "avc": true, "h264": true, "h265": true, "x264": true,
	"x265": true, "vp9": true, "av1": true, "web": true, "webdl": true,
	"webrip": true, "bd": true, "bdrip": true, "ddp": true, "dd": true,
	"truehd": true, "atmos": true, "10bit": true, "8bit": true,
}

func cleanMarkerText(s string) string {
	s = strings.ToLower(s)
	var b strings.Builder
	for _, r := range s {
		switch r {
		case '–', '—', '−', '‑', '‐', '‒', '―':
			r = '-'
		case '×':
			r = 'x'
		}
		if r == '-' || unicode.IsLetter(r) || unicode.IsDigit(r) {
			b.WriteRune(r)
		} else {
			b.WriteRune(' ')
		}
	}
	return strings.Join(strings.Fields(b.String()), " ")
}

func prepMarkerText(raw string) string {
	s := cleanMarkerText(raw)
	s = reSeasonAfter.ReplaceAllString(s, "${1}s${2}")
	s = reSeasonBefore.ReplaceAllString(s, "${1}s${2}")
	s = reEpisodeBefore.ReplaceAllString(s, "${1}e${2}")
	s = reEpisodeAfter.ReplaceAllString(s, "${1}e${2}")
	s = rePair.ReplaceAllString(s, "${1}s${2}e${3}")
	return strings.Join(strings.Fields(s), " ")
}

func groupAt(s string, ix []int, n int) string {
	if 2*n+1 >= len(ix) || ix[2*n] < 0 {
		return ""
	}
	return s[ix[2*n]:ix[2*n+1]]
}

func consumeMatches(s string, re *regexp.Regexp, accept func(s string, ix []int) bool) string {
	locs := re.FindAllStringSubmatchIndex(s, -1)
	if len(locs) == 0 {
		return s
	}
	var b strings.Builder
	last := 0
	for _, ix := range locs {
		if ix[0] < last || !accept(s, ix) {
			continue
		}
		b.WriteString(s[last:ix[0]])
		b.WriteByte(' ')
		last = ix[1]
	}
	b.WriteString(s[last:])
	return b.String()
}

func atTextBoundary(s string, end int) bool {
	if end >= len(s) {
		return true
	}
	r, _ := utf8.DecodeRuneInString(s[end:])
	return !unicode.IsLetter(r) && !unicode.IsDigit(r)
}

func technicalDashLeft(s string, dash int) bool {
	j := dash
	for j > 0 {
		r, size := utf8.DecodeLastRuneInString(s[:j])
		if !unicode.IsLetter(r) && !unicode.IsDigit(r) {
			break
		}
		j -= size
	}
	left := s[j:dash]
	if left == "" {
		return false
	}
	return technicalBeforeDash[left] || reTechnicalLeft.MatchString(left)
}

type parseMode int

const (
	modeFile parseMode = iota
	modeTitle
	modeFolder
)

func titleTailEpisode(residual string, q Query) (int, bool) {
	norm := words(residual)
	if norm == "" {
		return 0, false
	}
	best := ""
	for _, raw := range []string{q.Title, q.Original} {
		title := words(raw)
		if title == "" {
			continue
		}
		if norm != title && !strings.HasPrefix(norm, title+" ") {
			continue
		}
		if len(title) > len(best) {
			best = title
		}
	}
	if best == "" || norm == best {
		return 0, false
	}
	tail := strings.TrimSpace(strings.TrimPrefix(norm, best))
	fields := strings.Fields(tail)
	if len(fields) == 0 {
		return 0, false
	}
	m := reBareNum.FindStringSubmatch(fields[0])
	if m == nil {
		return 0, false
	}
	n, _ := strconv.Atoi(m[1])
	return n, true
}

func addTag(tag string, q Query, ms *markSet) {
	cleaned := cleanMarkerText(tag)
	if cleaned == "" {
		return
	}
	if m := reTagNum.FindStringSubmatch(cleaned); m != nil {
		n, _ := strconv.Atoi(m[1])
		if !skipTechnicalNumber(n, q, true) {
			ms.addEpisode(n, n, true)
		}
		return
	}
	if m := reTagRange.FindStringSubmatch(cleaned); m != nil {
		a, _ := strconv.Atoi(m[1])
		b, _ := strconv.Atoi(m[2])
		if skipTechnicalNumber(a, q, true) || skipTechnicalNumber(b, q, true) {
			return
		}
		ms.addEpisode(a, b, true)
		return
	}
	collectTextMarks(tag, modeTitle, q, ms)
}

func collectTextMarks(raw string, mode parseMode, q Query, ms *markSet) string {
	text := prepMarkerText(raw)
	text = consumeMatches(text, reSE, func(s string, ix []int) bool {
		if !atTextBoundary(s, ix[1]) {
			return false
		}
		season, _ := strconv.Atoi(groupAt(s, ix, 1))
		first, _ := strconv.Atoi(groupAt(s, ix, 2))
		last := first
		if g := groupAt(s, ix, 3); g != "" {
			last, _ = strconv.Atoi(g)
		}
		ms.addSeason(season, season)
		ms.addEpisode(first, last, true)
		return true
	})
	text = consumeMatches(text, reSDash, func(s string, ix []int) bool {
		if !atTextBoundary(s, ix[1]) {
			return false
		}
		season, _ := strconv.Atoi(groupAt(s, ix, 1))
		sep := groupAt(s, ix, 2)
		first, _ := strconv.Atoi(groupAt(s, ix, 3))
		version := groupAt(s, ix, 4)
		if mode != modeFile && version == "" && !strings.Contains(sep, " ") {
			return false
		}
		last := first
		if g := groupAt(s, ix, 5); g != "" {
			last, _ = strconv.Atoi(g)
		}
		ms.addSeason(season, season)
		ms.addEpisode(first, last, true)
		return true
	})
	text = consumeMatches(text, reSeason, func(s string, ix []int) bool {
		if !atTextBoundary(s, ix[1]) {
			return false
		}
		first, _ := strconv.Atoi(groupAt(s, ix, 1))
		last := first
		if g := groupAt(s, ix, 2); g != "" {
			last, _ = strconv.Atoi(g)
		}
		ms.addSeason(first, last)
		return true
	})
	text = consumeMatches(text, reE, func(s string, ix []int) bool {
		if !atTextBoundary(s, ix[1]) {
			return false
		}
		first, _ := strconv.Atoi(groupAt(s, ix, 1))
		last := first
		if g := groupAt(s, ix, 2); g != "" {
			last, _ = strconv.Atoi(g)
		}
		ms.addEpisode(first, last, true)
		return true
	})
	if mode == modeFile {
		text = consumeMatches(text, reDash, func(s string, ix []int) bool {
			if !atTextBoundary(s, ix[1]) || technicalDashLeft(s, ix[0]) {
				return false
			}
			first, _ := strconv.Atoi(groupAt(s, ix, 1))
			last := first
			if g := groupAt(s, ix, 2); g != "" {
				last, _ = strconv.Atoi(g)
			}
			ms.addEpisode(first, last, true)
			return true
		})
	}
	if mode == modeFile && len(ms.episodes) == 0 {
		trimmed := strings.TrimSpace(text)
		if m := reLeadNum.FindStringSubmatch(trimmed); m != nil {
			n, _ := strconv.Atoi(m[1])
			if !skipTechnicalNumber(n, q, true) {
				ms.addEpisode(n, n, false)
			}
		}
		if len(ms.episodes) == 0 {
			if n, ok := titleTailEpisode(trimmed, q); ok && !skipTechnicalNumber(n, q, true) {
				ms.addEpisode(n, n, false)
			}
		}
	}
	return text
}

func splitTags(s string) (string, []string) {
	var b strings.Builder
	var tags []string
	for i := 0; i < len(s); {
		c := s[i]
		if c == '[' || c == '(' || c == '{' {
			close := byte(']')
			if c == '(' {
				close = ')'
			} else if c == '{' {
				close = '}'
			}
			if j := strings.IndexByte(s[i+1:], close); j >= 0 {
				tags = append(tags, s[i+1:i+1+j])
				b.WriteByte(' ')
				i += j + 2
				continue
			}
		}
		if c == ']' || c == ')' || c == '}' {
			b.WriteByte(' ')
			i++
			continue
		}
		b.WriteByte(c)
		i++
	}
	return b.String(), tags
}

func parseBaseMarks(base string, q Query) markSet {
	var ms markSet
	main, tags := splitTags(base)
	for _, tag := range tags {
		addTag(tag, q, &ms)
	}
	collectTextMarks(main, modeFile, q, &ms)
	return ms
}

func parseFolderComponent(comp string, q Query) markSet {
	var folder markSet
	trimmed := strings.TrimSpace(comp)
	if trimmed == "" {
		return folder
	}
	if m := reFolderNum.FindStringSubmatch(trimmed); m != nil {
		n, _ := strconv.Atoi(m[1])
		if n >= 0 && n <= 999 && !isResolutionNumber(n) {
			folder.addSeason(n, n)
		}
		return folder
	}
	main, tags := splitTags(trimmed)
	for _, tag := range tags {
		var marks markSet
		addTag(tag, q, &marks)
		folder.seasons = append(folder.seasons, marks.seasons...)
	}
	var marks markSet
	collectTextMarks(main, modeFolder, q, &marks)
	folder.seasons = append(folder.seasons, marks.seasons...)
	return folder
}

func parsePathMarks(name string, q Query) parsedMarks {
	normalized := strings.ReplaceAll(name, "\\", "/")
	parts := strings.Split(normalized, "/")
	base := parts[len(parts)-1]
	base = strings.TrimSuffix(base, path.Ext(base))
	combined := parseBaseMarks(base, q)
	for _, dir := range parts[:len(parts)-1] {
		if dir == "" || dir == "." {
			continue
		}
		folder := parseFolderComponent(dir, q)
		combined.seasons = append(combined.seasons, folder.seasons...)
	}
	return combined.resolve()
}

func parseTextMarks(s string) parsedMarks {
	var ms markSet
	main, tags := splitTags(s)
	for _, tag := range tags {
		addTag(tag, Query{}, &ms)
	}
	collectTextMarks(main, modeTitle, Query{}, &ms)
	return ms.resolve()
}

type videoState int

const (
	videoReject videoState = iota
	videoUnrecognized
	videoMatch
)

type videoDecision struct {
	state  videoState
	marked bool
}

func classifyVideo(name string, q Query, row Result) videoDecision {
	marks := parsePathMarks(name, q)
	if marks.conflict {
		return videoDecision{state: videoReject, marked: marks.marked}
	}
	if q.Season == 0 {
		if marks.seasonKnown || (marks.episodeKnown && marks.episodeStrong) {
			return videoDecision{state: videoReject, marked: marks.marked}
		}
		return videoDecision{state: videoUnrecognized, marked: marks.marked}
	}
	rowSeasonSet := row.FirstSeason > 0 || row.LastSeason > 0
	rowFirst, rowLast := row.FirstSeason, row.LastSeason
	if rowSeasonSet {
		if rowFirst == 0 {
			rowFirst = rowLast
		}
		if rowLast == 0 {
			rowLast = rowFirst
		}
		if rowFirst > rowLast {
			rowFirst, rowLast = rowLast, rowFirst
		}
		explicitSeason := marks.seasonKnown && marks.seasonFirst == marks.seasonLast && marks.seasonFirst == q.Season
		if (q.Season < rowFirst || q.Season > rowLast) && !explicitSeason {
			return videoDecision{state: videoReject, marked: marks.marked}
		}
	}
	seasonOK := false
	ambiguousSeason := false
	if marks.seasonKnown {
		if q.Season < marks.seasonFirst || q.Season > marks.seasonLast {
			return videoDecision{state: videoReject, marked: marks.marked}
		}
		if marks.seasonFirst == marks.seasonLast {
			seasonOK = true
		} else {
			ambiguousSeason = true
		}
	} else if rowSeasonSet {
		if rowFirst == rowLast {
			seasonOK = true
		} else {
			ambiguousSeason = true
		}
	} else {
		seasonOK = true
	}
	if marks.episodeKnown {
		if marks.episodeFirst > marks.episodeLast || marks.episodeFirst != marks.episodeLast {
			return videoDecision{state: videoReject, marked: marks.marked}
		}
		if marks.episodeFirst != q.Episode {
			return videoDecision{state: videoReject, marked: marks.marked}
		}
		if ambiguousSeason {
			return videoDecision{state: videoUnrecognized, marked: marks.marked}
		}
		if seasonOK {
			return videoDecision{state: videoMatch, marked: marks.marked}
		}
		return videoDecision{state: videoReject, marked: marks.marked}
	}
	return videoDecision{state: videoUnrecognized, marked: marks.marked}
}
