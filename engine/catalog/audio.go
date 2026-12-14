package catalog

import (
	"regexp"
	"strings"
)

var (
	foreignLabel  = regexp.MustCompile(`(?:^| )(?:ukr?|ua|ukrainian|украинск\p{L}*|українськ\p{L}*|eng?|english|английск\p{L}*|jpn|ja|japanese|японск\p{L}*|bel|belarusian|белорусск\p{L}*|deu|german|немецк\p{L}*|fra|french|французск\p{L}*|spa|spanish|испанск\p{L}*)(?: |$)`)
	noSound       = regexp.MustCompile(`(?:^| )(?:нет|без|не|отсутствует|отсутствуют|no|without)(?: |$)`)
	subtitles     = regexp.MustCompile(`(?:^| )(?:субтитр\p{L}*|сабы|суб|subs?|subtitles?)(?: |$)`)
	commentary    = regexp.MustCompile(`(?:^| )(?:комментар\p{L}*|тифлокомментар\p{L}*|commentary)(?: |$)`)
	audioTerm     = regexp.MustCompile(`^(?:audio|dub|dubbed|mvo|dvo|avo|дубляж|дублированный|дублирование|озвучка|многоголосый|двухголосый|одноголосый|аудио|звук|перевод|дорожк[аи]|ac3|dts|aac)$`)
	trackCount    = regexp.MustCompile(`\d+[xх](rus|рус|dub|mvo|dvo|avo)`)
	audioNumber   = regexp.MustCompile(`(?:audio|аудио|дорожка)\s*#?\d+\s*:`)
	subtitleLabel = regexp.MustCompile(`(?:субтитры|subtitles?|subs?)\s*:`)
)

func russian(token string) bool {
	switch strings.ToLower(strings.TrimSpace(token)) {
	case "ru", "rus", "russian", "рус", "русский", "русская", "русское", "русском", "русского", "русскую":
		return true
	}
	return false
}

func label(text string) string {
	for _, t := range strings.Fields(words(text)) {
		switch t {
		case "dub", "dubbed", "дубляж", "дублированный", "дублирование":
			return "Русский дубляж"
		case "mvo", "многоголосый":
			return "Русский многоголосый"
		case "dvo", "двухголосый":
			return "Русский двухголосый"
		case "avo", "одноголосый":
			return "Русский одноголосый"
		}
	}
	return "Русская озвучка"
}

func declared(details string) string {
	details = strings.ToLower(details)
	details = audioNumber.ReplaceAllString(details, "audio:")
	details = trackCount.ReplaceAllString(details, " $1")
	details = subtitleLabel.ReplaceAllString(details, "|$0")
	sections := strings.FieldsFunc(details, func(r rune) bool { return r == '|' || r == ';' || r == '\n' })
	for _, section := range sections {
		s := words(section)
		if noSound.MatchString(s) || subtitles.MatchString(s) || commentary.MatchString(s) {
			continue
		}
		prev := ""
		for _, token := range strings.Fields(s) {
			switch token {
			case "официальный", "полный", "лицензионный", "закадровый", "профессиональный":
				continue
			}
			if russian(token) && audioTerm.MatchString(prev) || russian(prev) && audioTerm.MatchString(token) {
				return label(s)
			}
			prev = token
		}
	}
	return ""
}

// JacRed includes audio and subtitle streams together in ffprobe. A contradictory
// audio stream list overrides both parsed title tags and the aggregate language list.
func (r release) russianAudio() string {
	details := r.Title + "|" + r.Description
	evidence := declared(details)
	hasAudio, hasRussianSub := false, false
	for _, ff := range r.FFprobe {
		lang := ff.Tags.Language
		if ff.Kind == "subtitle" && russian(lang) {
			hasRussianSub = true
		}
		if ff.Kind != "audio" {
			continue
		}
		hasAudio = true
		title := words(ff.Tags.Title)
		if commentary.MatchString(title) || foreignLabel.MatchString(title) {
			continue
		}
		if russian(lang) || (lang == "" || lang == "und") && (russian(title) || declared(title) != "") {
			if result := label(title); result != "Русская озвучка" {
				return result
			}
			if evidence != "" {
				return evidence
			}
			return label(strings.Join(r.Info.Voices, " "))
		}
	}
	if hasAudio {
		return ""
	}
	hasRussian, hasLanguage := false, false
	for _, lang := range r.Languages {
		if russian(lang) {
			hasRussian = true
		}
		if lang != "" && lang != "und" {
			hasLanguage = true
		}
	}
	if hasLanguage && !hasRussian {
		return ""
	}
	if evidence != "" {
		return evidence
	}
	if hasRussianSub || subtitles.MatchString(words(details)) || noSound.MatchString(words(details)) {
		return ""
	}
	if hasRussian {
		return label(strings.Join(r.Info.Voices, " "))
	}
	return ""
}
