package catalog

import (
	"regexp"
	"strconv"
	"strings"
)

var (
	animeTail      = regexp.MustCompile(`^(?:tv|тв|ova|она|ona|[0-9]{1,4} (?:из|серий|серии)|[0-9]{1,4} [0-9]{1,4} (?:из|серий|серии))(?: |$)`)
	animeRange     = regexp.MustCompile(`(?i)(?:^|[\s\[(,])(\d{1,4})\s*[-–—]\s*(\d{1,4})\s*(?:серии|серий|эпизод\p{L}*|из|of|episodes?)`)
	animeCount     = regexp.MustCompile(`(?i)(?:^|[\s\[(,])(\d{1,4})\s*(?:из\s*\d+|of\s*\d+|серий|episodes?)(?:\s|[)\],]|$)`)
	animeExtra     = regexp.MustCompile(`(?:^| )(?:ncop|nced|op|ed|opening|ending|ova|special|спешл|опенинг|эндинг)\d*(?: |$)`)
	animeFile      = regexp.MustCompile(`(?i)(?:^|[\s._])(?:episode|ep|серия|[-–—])[\s._-]*(\d{1,4})(?:v\d+)?(?:$|[\s._\[])`)
	animeLead      = regexp.MustCompile(`^(\d{1,4})(?:v\d+)?(?: |$)`)
	animeBracket   = regexp.MustCompile(`(?i)\[(\d{1,4})(?:v\d+)?\]`)
	technicalLabel = regexp.MustCompile(`(?:^| )(?:aac|he aac|ac3|ac 3|eac3|dts|flac|mp3|opus|stereo|kbps|kbit|(?:ep|episode|серия) ?[0-9]+)(?: |$)|^(?:ru|rus|audio|track|дорожка)? ?[0-9 ]+$`)
	voiceLabel     = regexp.MustCompile(`^[\p{L}\d][\p{L}\d _()+.×-]{0,40}$`)
	voiceExtra     = regexp.MustCompile(`(?i)\s*[,|/]\s*(?:aac|ac3|dts|flac|mp3|eac3).*$`)
)

// Anime is often indexed as a complete run without a season marker.
// A partial run "12 из 37" only covers the first 12 episodes.
func animeSpan(title string) (int, int) {
	if m := animeRange.FindStringSubmatch(title); m != nil {
		a, _ := strconv.Atoi(m[1])
		b, _ := strconv.Atoi(m[2])
		if a > 0 && a <= b {
			return a, b
		}
		return 0, 0
	}
	if m := animeCount.FindStringSubmatch(title); m != nil {
		b, _ := strconv.Atoi(m[1])
		if b > 0 {
			return 1, b
		}
	}
	return 0, 0
}
func animeNumber(base string, q Query) int {
	m := animeFile.FindAllStringSubmatch(base, -1)
	m = append(m, animeBracket.FindAllStringSubmatch(base, -1)...)
	number := 0
	for _, hit := range m {
		n, _ := strconv.Atoi(hit[1])
		if n == q.Year || n == 720 || n == 1080 || n == 2160 {
			continue
		}
		if number != 0 && n != number {
			return -1
		}
		number = n
	}
	if number > 0 {
		return number
	}
	normal := words(base)
	for _, name := range []string{words(q.Title), words(q.Original)} {
		if name == "" || !strings.HasPrefix(normal, name+" ") {
			continue
		}
		if hit := animeLead.FindStringSubmatch(normal[len(name)+1:]); hit != nil {
			n, _ := strconv.Atoi(hit[1])
			if n != q.Year && n != 720 && n != 1080 && n != 2160 {
				return n
			}
		}
	}
	return 0
}

// Prefer labels from actual Russian audio streams. Keep tracker prose,
// links, language-only labels and commentary out of the studio picker.
func (r release) studios() []string {
	var result []string
	seen := map[string]bool{}
	add := func(raw string) {
		clean := strings.ReplaceAll(voiceExtra.ReplaceAllString(raw, ""), " / ", " ")
		name := strings.Join(strings.Fields(clean), " ")
		key := words(name)
		if len(result) >= 24 || seen[key] || technicalLabel.MatchString(key) || foreignLabel.MatchString(key) || !voiceLabel.MatchString(name) || russian(key) || audioTerm.MatchString(key) || commentary.MatchString(key) || subtitles.MatchString(key) || strings.Contains(name, "..") {
			return
		}
		switch key {
		case "original", "rus dub", "rus mvo", "dub rus", "лицензия", "дубляжная", "стерео", "профессиональный многоголосый", "русская озвучка", "русский дубляж", "оригинал", "профессиональный", "любительский":
			return
		}
		seen[key] = true
		result = append(result, name)
	}
	// Release-wide names have no language association. They are only
	// useful for unambiguous single-language releases.
	onlyRussian := true
	confirmed := false
	for _, ff := range r.FFprobe {
		if ff.Kind != "audio" {
			continue
		}
		if russian(ff.Tags.Language) && !foreignLabel.MatchString(words(ff.Tags.Title)) {
			confirmed = true
			add(ff.Tags.Title)
		} else {
			onlyRussian = false
		}
	}
	if len(result) != 0 {
		return result
	}
	for _, lang := range r.Languages {
		if !russian(lang) {
			return nil
		}
		confirmed = true
	}
	if onlyRussian && confirmed {
		for _, name := range r.Info.Voices {
			add(name)
		}
		if len(result) > 1 {
			return nil
		}
	}
	return result
}
