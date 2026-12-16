package catalog

import (
	"slices"
	"testing"
)

func TestBonusPathKeepsBonusWordsInsideTitle(t *testing.T) {
	for _, tc := range []struct {
		name string
		q    Query
		row  Result
		path string
	}{
		{
			name: "movie menu",
			q:    Query{Title: "Меню", Original: "The Menu", Year: 2022},
			path: "The.Menu.2022.mkv",
		},
		{
			name: "series interview folder and file",
			q:    Query{Title: "Интервью с вампиром", Original: "Interview with the Vampire", Year: 2022, Season: 1, Episode: 2},
			row:  Result{FirstSeason: 1, LastSeason: 1, FirstEpisode: 1, LastEpisode: 10},
			path: "Interview with the Vampire/Interview.with.the.Vampire.S01E02.mkv",
		},
		{
			name: "anime special folder and file",
			q:    Query{Title: "Special A", Original: "Special A", Year: 2008, Season: 1, Episode: 3, Anime: true},
			row:  Result{FirstSeason: 1, LastSeason: 1, FirstEpisode: 1, LastEpisode: 24},
			path: "Special A/Special A - 03.mkv",
		},
	} {
		t.Run(tc.name, func(t *testing.T) {
			paths := []string{tc.path}
			if got := VideoCandidates(paths, []int64{1000}, tc.q, tc.row); !slices.Equal(got, []int{0}) {
				t.Fatalf("VideoCandidates(%q) = %v", tc.path, got)
			}
			if got, err := Select(paths, []int64{1000}, tc.q, tc.row); err != nil || got != 0 {
				t.Fatalf("Select(%q) = %d, %v", tc.path, got, err)
			}
		})
	}
}

func TestBonusPathRejectsMarkersAroundMatchingTitle(t *testing.T) {
	movie := Query{Title: "Меню", Original: "The Menu", Year: 2022}
	series := Query{Title: "Интервью с вампиром", Original: "Interview with the Vampire", Year: 2022, Season: 1, Episode: 2}
	anime := Query{Title: "Special A", Original: "Special A", Year: 2008, Season: 1, Episode: 3, Anime: true}
	for _, tc := range []struct {
		name string
		q    Query
		path string
	}{
		{"menu trailer next to title", movie, "The.Menu.2022.Trailer.mkv"},
		{"menu extras folder", movie, "Extras/The.Menu.2022.mkv"},
		{"interview bonus next to title", series, "Interview.with.the.Vampire.S01E02.Bonus.mkv"},
		{"interview extras folder", series, "Interview with the Vampire/Extras/Interview.with.the.Vampire.S01E02.mkv"},
		{"special ncop next to title", anime, "Special A/Special A - 03 - NCOP.mkv"},
		{"special marker next to title", anime, "Special A/Special A - Special - 03.mkv"},
		{"special extras folder", anime, "Special A/Extras/Special A - 03.mkv"},
		{"special open next to title", anime, "Special A/Special A - OP.mkv"},
	} {
		t.Run(tc.name, func(t *testing.T) {
			if !isBonusPath(tc.path, tc.q) {
				t.Fatalf("isBonusPath(%q) = false", tc.path)
			}
			if got := VideoCandidates([]string{tc.path}, []int64{1000}, tc.q, Result{}); len(got) != 0 {
				t.Fatalf("VideoCandidates(%q) = %v", tc.path, got)
			}
		})
	}
}

func TestBonusPathRequiresWholeTitleMatch(t *testing.T) {
	for _, tc := range []struct {
		name string
		q    Query
		path string
		want bool
	}{
		{"bare menu marker with title", Query{Title: "The Menu"}, "Menu.mkv", true},
		{"partial word menu plural", Query{Title: "The Menu"}, "The.Menus.2022.mkv", true},
		{"partial title special", Query{Title: "Special A", Anime: true}, "Special - 03.mkv", true},
		{"partial word special plural", Query{Title: "Special A", Anime: true}, "Specials A - 03.mkv", true},
		{"empty title keeps extras marker", Query{}, "Extras/Film.mkv", true},
		{"punctuation title keeps menu marker", Query{Title: " !!! ", Original: "---"}, "The.Menu.mkv", true},
		{"empty title without marker", Query{}, "Film.mkv", false},
	} {
		t.Run(tc.name, func(t *testing.T) {
			if got := isBonusPath(tc.path, tc.q); got != tc.want {
				t.Fatalf("isBonusPath(%q) = %v, want %v", tc.path, got, tc.want)
			}
		})
	}
}
