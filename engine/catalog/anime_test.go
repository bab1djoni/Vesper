package catalog

import (
	"encoding/json"
	"strings"
	"testing"
)

func TestAnimeSeriesRun(t *testing.T) {
	q := Query{Title: "Тетрадь смерти", Original: "Death Note", Year: 2006, Season: 1, Episode: 37, Anime: true}
	r := release{Tracker: "rutor", InfoHash: strings.Repeat("a", 40), Languages: []string{"rus"}}
	for _, title := range []string{"Тетрадь Смерти / Death Note [TV] [37 из 37] [2006]", "Тетрадь смерти (1-37 серии из 37) / Death Note / 2006-2007", "Death Note | Тетрадь Смерти [2006, TV, 37 из 37]", "Death Note (2006) (37 серий)"} {
		r.Title = title
		row, ok := r.match(q)
		if !ok || row.FirstEpisode != 1 || row.LastEpisode != 37 {
			t.Errorf("missing complete run %s", title)
		}
		ordinary := q
		ordinary.Anime = false
		if _, ok = r.match(ordinary); ok {
			t.Error("non-anime behavior changed")
		}
	}
	for _, title := range []string{"Death Note (2006) [12 из 37]", "Death Note (2017) [37 из 37]", "Death Note (2006)", "Death Note (2006) S02E37", "Death Note: Rewrite (2006) [37 из 37]"} {
		r.Title = title
		if _, ok := r.match(q); ok {
			t.Errorf("wrong release %s", title)
		}
	}
}
func TestAnimeEpisodeSelection(t *testing.T) {
	q := Query{Title: "Тетрадь смерти", Original: "Death Note", Year: 2006, Season: 1, Episode: 2, Anime: true}
	row := Result{FirstSeason: 1, LastSeason: 1, FirstEpisode: 1, LastEpisode: 37}
	for _, name := range []string{"[Group] Death Note - 02 [1080p].mkv", "Death.Note.02.mkv", "DN - 02v2.mkv", "02. Title.mp4", "S01E02.mkv"} {
		i, err := Select([]string{"[Group] Death Note - 01.mkv", name, "Opening - 02.mp4", "Death Note - 03.mkv"}, []int64{12, 34, 11, 45}, q, row)
		if err != nil || i != 1 {
			t.Errorf("episode %s %d", name, i)
		}
	}
	if _, err := Select([]string{"Death Note - 02.mkv", "02.mkv"}, []int64{1, 1}, q, row); err == nil {
		t.Error("ambiguous")
	}
}
func TestAnimeVoices(t *testing.T) {
	var r release
	err := json.Unmarshal([]byte(`{"ffprobe":[{"codec_type":"audio","tags":{"language":"rus","title":"СВ-Дубль"}},{"codec_type":"audio","tags":{"language":"rus","title":"Mega-Anime, AAC 150"}},{"codec_type":"audio","tags":{"language":"rus","title":"https://ignored"}},{"codec_type":"subtitle","tags":{"language":"rus","title":"Titles"}},{"codec_type":"audio","tags":{"language":"jpn","title":"Original"}}]}`), &r)
	if err != nil || strings.Join(r.studios(), "|") != "СВ-Дубль|Mega-Anime" {
		t.Fatal("wrong studios")
	}
}
func TestMixedLanguagesNeverBorrowStudioFromRelease(t *testing.T) {
	var r release
	if err := json.Unmarshal([]byte(`{"info":{"voices":["Mega-Anime","2x2","QTV"]},"languages":["rus","ukr","jpn"],"ffprobe":[{"codec_type":"audio","tags":{"language":"rus","title":"2x2 / Mega-Anime"}},{"codec_type":"audio","tags":{"language":"ukr","title":"QTV / Kharkiv"}}]}`), &r); err != nil {
		t.Fatal(err)
	}
	if got := strings.Join(r.studios(), "|"); got != "2x2 Mega-Anime" {
		t.Errorf("mixed-language labels %q", got)
	}
	r.FFprobe[0].Tags.Title = ""
	if len(r.studios()) != 0 {
		t.Error("untitled Russian audio borrowed other voices")
	}
	r.FFprobe = nil
	if len(r.studios()) != 0 {
		t.Error("mixed-language summary leaked a studio")
	}
	r.Languages = []string{"rus"}
	r.Info.Voices = []string{"СВ-Дубль", "Дубляж"}
	if got := strings.Join(r.studios(), "|"); got != "СВ-Дубль" {
		t.Error("missing unambiguous single-language studio")
	}
}
func TestNoTechnicalOrForeignVoiceNames(t *testing.T) {
	var r release
	if err := json.Unmarshal([]byte(`{"ffprobe":[{"codec_type":"audio","tags":{"language":"rus","title":"Ukrainian QTV"}}]}`), &r); err != nil {
		t.Fatal(err)
	}
	if r.russianAudio() != "" || len(r.studios()) > 0 {
		t.Fatal("conflicting language")
	}
	for _, name := range []string{"AAC-LC", "Ru-1", "Cowboy bebop ep1", "English", "Субтитры", "Комментарий"} {
		r.FFprobe[0].Tags.Title = name
		if len(r.studios()) != 0 {
			t.Errorf("not a studio %s", name)
		}
	}
}
