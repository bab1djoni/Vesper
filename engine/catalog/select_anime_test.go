package catalog

import (
	"slices"
	"testing"
)

func animeQuery(season, episode int) Query {
	return Query{Title: "Фрирен", Original: "Frieren", Year: 2023, Season: season, Episode: episode, Anime: true}
}

func onePieQuery(episode int) Query {
	return Query{Title: "Ван-Пис", Original: "One Piece", Year: 1999, Season: 1, Episode: episode, Anime: true}
}

func testSizes(n int) []int64 {
	sizes := make([]int64, n)
	for i := range sizes {
		sizes[i] = 1000
	}
	return sizes
}

func TestAnimeSelectionFormats(t *testing.T) {
	row1 := Result{FirstSeason: 1, LastSeason: 1, FirstEpisode: 1, LastEpisode: 28}
	row2 := Result{FirstSeason: 2, LastSeason: 2, FirstEpisode: 1, LastEpisode: 12}
	row2Wide := Result{FirstSeason: 1, LastSeason: 2, FirstEpisode: 1, LastEpisode: 28}
	for _, tc := range []struct {
		name string
		q    Query
		row  Result
		path string
	}{
		{"group-dash", animeQuery(1, 3), row1, "[SubsPlease] Frieren - 03 [1080p] [ABCD1234].mkv"},
		{"group-bare", animeQuery(1, 3), row1, "[SubsPlease] Frieren 03 [1080p].mkv"},
		{"group-bracket", animeQuery(1, 3), row1, "[Group] Frieren [03] [1080p].mkv"},
		{"season-dash-version", animeQuery(2, 3), row2, "Frieren S02 - 03v2 [1080p].mkv"},
		{"season-dash", animeQuery(2, 3), row2, "Frieren S02 - 03 [1080p].mkv"},
		{"season-ep", animeQuery(2, 3), row2, "Frieren S02 Ep03 [1080p].mkv"},
		{"ep", animeQuery(1, 3), row1, "Frieren Ep03 [1080p].mkv"},
		{"ep-dot", animeQuery(1, 3), row1, "Frieren Ep.03.mkv"},
		{"bracket-version", animeQuery(1, 3), row1, "Frieren [03v2].mkv"},
		{"parenthesis", animeQuery(1, 3), row1, "Frieren (03) [1080p].mkv"},
		{"standard", animeQuery(1, 3), row1, "Frieren S01E03.mkv"},
		{"dotted-season", animeQuery(1, 3), row1, "Frieren S01.E03.mkv"},
		{"pair", animeQuery(1, 3), row1, "Frieren 1x03.mkv"},
		{"dash-version", animeQuery(1, 3), row1, "Frieren - 03v2.mkv"},
		{"compact-season-dash", animeQuery(2, 3), row2, "[Group] Frieren S02-03v2 [1080p].mkv"},
		{"long-leading", onePieQuery(1071), Result{FirstSeason: 1, LastSeason: 1, FirstEpisode: 1, LastEpisode: 1100}, "1071.mkv"},
		{"long-dash", onePieQuery(1071), Result{FirstSeason: 1, LastSeason: 1, FirstEpisode: 1, LastEpisode: 1100}, "One Piece - 1071 [1080p].mkv"},
		{"long-ep", onePieQuery(1071), Result{FirstSeason: 1, LastSeason: 1, FirstEpisode: 1, LastEpisode: 1100}, "[Group] One Piece Ep1071 [1080p].mkv"},
		{"long-bracket", onePieQuery(1071), Result{FirstSeason: 1, LastSeason: 1, FirstEpisode: 1, LastEpisode: 1100}, "[Group] One Piece [1071][1080p].mkv"},
		{"long-season-ep", onePieQuery(1071), Result{FirstSeason: 1, LastSeason: 1, FirstEpisode: 1, LastEpisode: 1100}, "One Piece S01E1071.mkv"},
		{"long-1080-dash", onePieQuery(1080), Result{FirstSeason: 1, LastSeason: 1, FirstEpisode: 1, LastEpisode: 1100}, "One Piece - 1080.mkv"},
		{"long-1080-bracket", onePieQuery(1080), Result{FirstSeason: 1, LastSeason: 1, FirstEpisode: 1, LastEpisode: 1100}, "One Piece [1080].mkv"},
		{"numeric-folder", animeQuery(2, 3), row2Wide, "Frieren/2/Frieren - 03.mkv"},
		{"numeric-folder-zero", animeQuery(2, 3), row2, "Frieren/02/Frieren [03][1080p].mkv"},
		{"season-word-folder", animeQuery(2, 3), row2, "Frieren/Season 2/Frieren - 03.mkv"},
		{"season-s-folder", animeQuery(2, 3), row2, "Frieren/S02/Frieren S02 - 03v2.mkv"},
		{"season-ru-folder", animeQuery(2, 3), row2, "Frieren/Сезон 2/Frieren Ep03.mkv"},
		{"season-ru-after-folder", animeQuery(2, 3), row2, "Frieren/2 сезон/Frieren [03].mkv"},
		{"season-ordinal-folder", animeQuery(2, 3), row2, "Frieren/2nd Season/Frieren - 03.mkv"},
		{"backslash-folder", animeQuery(2, 3), row2, "Frieren\\Season 2\\Frieren - 03.mkv"},
	} {
		t.Run(tc.name, func(t *testing.T) {
			got, err := Select([]string{tc.path}, []int64{1000}, tc.q, tc.row)
			if err != nil || got != 0 {
				t.Fatalf("Select(%q) = %d, %v", tc.path, got, err)
			}
			if candidates := VideoCandidates([]string{tc.path}, []int64{1000}, tc.q, tc.row); !slices.Equal(candidates, []int{0}) {
				t.Fatalf("VideoCandidates(%q) = %v", tc.path, candidates)
			}
		})
	}
}

func TestAnimeSelectionWithDecoys(t *testing.T) {
	q := animeQuery(1, 3)
	row := Result{FirstSeason: 1, LastSeason: 1, FirstEpisode: 1, LastEpisode: 28}
	paths := []string{
		"Frieren - 01.mkv",
		"Frieren - 04.mkv",
		"Frieren - OP.mkv",
		"Frieren - ED1.mkv",
		"Frieren - NCOP.mkv",
		"Frieren - NCED2.mkv",
		"Frieren - Opening - 03.mkv",
		"Frieren - Ending - 03.mkv",
		"Frieren - OVA - 03.mkv",
		"Frieren - Special - 03.mkv",
		"Frieren - Sample - 03.mkv",
		"Frieren - Bonus 03.mkv",
		"Bonus/Frieren - 03.mkv",
		"Specials/Frieren - 03.mkv",
		"Extras/Frieren - 03.mkv",
		"Frieren - 03 [1080p].mkv",
		"Frieren S02E03.mkv",
		"Frieren S01E04.mkv",
	}
	got, err := Select(paths, testSizes(len(paths)), q, row)
	if err != nil || got != 15 {
		t.Fatalf("Select = %d, %v", got, err)
	}
	if candidates := VideoCandidates(paths, testSizes(len(paths)), q, row); !slices.Equal(candidates, []int{15}) {
		t.Fatalf("VideoCandidates = %v", candidates)
	}
}

func TestAnimeSelectionAmbiguityAndConflicts(t *testing.T) {
	q := animeQuery(1, 3)
	row := Result{FirstSeason: 1, LastSeason: 1, FirstEpisode: 1, LastEpisode: 28}
	for _, tc := range []struct {
		name  string
		paths []string
	}{
		{"same-file-episodes", []string{"Frieren S01E03 S01E04.mkv"}},
		{"same-file-seasons", []string{"Frieren S01E03 S02E03.mkv"}},
		{"same-file-brackets", []string{"[01][02].mp4"}},
		{"numeric-folder-conflict", []string{"2/Frieren S01E03.mkv"}},
		{"season-folder-conflict", []string{"Season 2/Frieren S01E03.mkv"}},
		{"foreign-season", []string{"Frieren S02E03.mkv"}},
		{"foreign-episode", []string{"Frieren - 04.mkv"}},
		{"episode-range", []string{"Frieren S01E03-04.mkv"}},
		{"two-matches", []string{"Frieren - 03 [1080p].mkv", "Frieren - 03v2 [720p].mkv"}},
		{"number-and-season", []string{"03.mp4", "S01E03.mkv"}},
	} {
		t.Run(tc.name, func(t *testing.T) {
			sizes := testSizes(len(tc.paths))
			for i := range sizes {
				sizes[i] = int64(100 + i*999999)
			}
			if idx, err := Select(tc.paths, sizes, q, row); err == nil || idx != -1 {
				t.Fatalf("Select = %d, %v", idx, err)
			}
		})
	}
	// Ambiguous matches and unrecognized files stay selectable by hand, while
	// foreign episodes and bonuses do not.
	paths := []string{
		"Frieren - 03 [1080p].mkv",
		"Frieren - 03v2 [720p].mkv",
		"Mystery.mkv",
		"Frieren - 04.mkv",
		"Frieren - OP.mkv",
	}
	if candidates := VideoCandidates(paths, []int64{9, 1, 5, 7, 3}, q, row); !slices.Equal(candidates, []int{0, 1, 2}) {
		t.Fatalf("VideoCandidates = %v", candidates)
	}
	if candidates := VideoCandidates([]string{"Frieren S01E03 S01E04.mkv"}, []int64{10}, q, row); len(candidates) != 0 {
		t.Fatalf("conflicting file offered: %v", candidates)
	}
}

func TestSingleUnmarkedFallbackIgnoresBonusesAndUnsafe(t *testing.T) {
	q := animeQuery(1, 3)
	row := Result{FirstSeason: 1, LastSeason: 1, FirstEpisode: 3, LastEpisode: 3}
	paths := []string{"Frieren.mkv", "Frieren - OP.mkv", "Frieren - Sample 03.mkv", "../Frieren - 03.mkv"}
	if idx, err := Select(paths, testSizes(len(paths)), q, row); err != nil || idx != 0 {
		t.Fatalf("Select = %d, %v", idx, err)
	}
	if candidates := VideoCandidates(paths, testSizes(len(paths)), q, row); !slices.Equal(candidates, []int{0}) {
		t.Fatalf("VideoCandidates = %v", candidates)
	}
	if _, err := Select([]string{"Frieren.mkv"}, []int64{1000}, q, Result{FirstSeason: 1, LastSeason: 1, FirstEpisode: 1, LastEpisode: 28}); err == nil {
		t.Fatal("row range accepted for unmarked file")
	}
}

func TestVideoCandidatesFilters(t *testing.T) {
	q := animeQuery(1, 3)
	row := Result{FirstSeason: 1, LastSeason: 1, FirstEpisode: 1, LastEpisode: 28}
	paths := []string{
		"Frieren - 03 [1080p].mkv",
		"unrecognized.mkv",
		"Frieren - 04.mkv",
		"Frieren - 03.mkv",
		"Frieren - 03.mkv",
		"Frieren - 03.txt",
		"../Frieren - 03.mkv",
		"/abs/Frieren - 03.mkv",
		"C:\\abs\\Frieren - 03.mkv",
		"Season 2\\Frieren - 03.mkv",
		"Frieren - OP.mkv",
		"Frieren - Sample - 03.mkv",
		"[Group] Frieren [03][1080p].mkv",
		"Frieren S02E03.mkv",
		"Frieren - 03.mkv",
		"Frieren - 03v2.mkv",
		"Season 1\\Frieren - 03.mkv",
	}
	sizes := []int64{100, 200, 300, 0, -5, 100, 100, 100, 100, 100, 100, 100, 100, 100, 1, 1, 100}
	if got := VideoCandidates(paths, sizes, q, row); !slices.Equal(got, []int{0, 1, 12, 14, 15, 16}) {
		t.Fatalf("VideoCandidates = %v", got)
	}
	if got := VideoCandidates(paths[:2], sizes[:1], q, row); got != nil {
		t.Fatalf("length mismatch = %v", got)
	}
	if got := VideoCandidates(paths, sizes, Query{}, row); got != nil {
		t.Fatalf("invalid query = %v", got)
	}
	if got := VideoCandidates(nil, nil, q, row); len(got) != 0 {
		t.Fatalf("empty input = %v", got)
	}

	movie := Query{Title: "Film", Original: "Film", Year: 2024}
	movieRow := Result{}
	moviePaths := []string{"Film.mkv", "Film S01E01.mkv", "Film - Trailer.mkv", "Film Sample.mp4", "Film Bonus.avi", "Film Extras.mkv"}
	if got := VideoCandidates(moviePaths, testSizes(len(moviePaths)), movie, movieRow); !slices.Equal(got, []int{0}) {
		t.Fatalf("movie candidates = %v", got)
	}
	if idx, err := Select(moviePaths, testSizes(len(moviePaths)), movie, movieRow); err != nil || idx != 0 {
		t.Fatalf("movie Select = %d, %v", idx, err)
	}
}

func TestAnimeSelectionRegressionsBeforeAfter(t *testing.T) {
	for _, tc := range []struct {
		name string
		q    Query
		row  Result
		path string
		want int
	}{
		{"S02 dash version", animeQuery(2, 3), Result{FirstSeason: 2, LastSeason: 2, FirstEpisode: 1, LastEpisode: 28}, "[SubsPlease] Frieren S02 - 03v2 [1080p].mkv", 0},
		{"S02 Ep03", animeQuery(2, 3), Result{FirstSeason: 2, LastSeason: 2, FirstEpisode: 1, LastEpisode: 28}, "[Group] Frieren S02 Ep03 [1080p].mkv", 0},
		{"group bare", animeQuery(1, 3), Result{FirstSeason: 1, LastSeason: 1, FirstEpisode: 1, LastEpisode: 28}, "[SubsPlease] Frieren 03 [1080p].mkv", 0},
		{"long leading", onePieQuery(1071), Result{FirstSeason: 1, LastSeason: 1, FirstEpisode: 1, LastEpisode: 1100}, "1071.mkv", 0},
		{"long 1080", onePieQuery(1080), Result{FirstSeason: 1, LastSeason: 1, FirstEpisode: 1, LastEpisode: 1100}, "One Piece - 1080.mkv", 0},
		{"numeric folder", animeQuery(2, 3), Result{FirstSeason: 1, LastSeason: 2, FirstEpisode: 1, LastEpisode: 28}, "Frieren/2/Frieren - 03.mkv", 0},
		{"bonus folder excluded", animeQuery(1, 3), Result{FirstSeason: 1, LastSeason: 1, FirstEpisode: 1, LastEpisode: 28}, "Specials/Frieren - 03.mkv", -1},
		{"conflicting episodes excluded", animeQuery(1, 3), Result{FirstSeason: 1, LastSeason: 1, FirstEpisode: 1, LastEpisode: 28}, "Frieren S01E03 S01E04.mkv", -1},
		{"numeric folder conflict excluded", animeQuery(1, 3), Result{FirstSeason: 1, LastSeason: 1, FirstEpisode: 1, LastEpisode: 28}, "2/Frieren S01E03.mkv", -1},
	} {
		t.Run(tc.name, func(t *testing.T) {
			idx, err := Select([]string{tc.path}, []int64{1000}, tc.q, tc.row)
			if tc.want < 0 {
				if err == nil || idx != -1 {
					t.Fatalf("Select = %d, %v", idx, err)
				}
				return
			}
			if err != nil || idx != tc.want {
				t.Fatalf("Select = %d, %v", idx, err)
			}
		})
	}
}

func TestAnimeTitleMarks(t *testing.T) {
	q := animeQuery(2, 3)
	for _, title := range []string{
		"Frieren S02 - 03v2 [1080p] (2023)",
		"Frieren S02 - 03 [1080p] (2023)",
		"Frieren S02 Ep03 (2023)",
	} {
		pack, ok := (release{Title: title}).matchesTitle(q)
		if !ok || pack.first != 2 || pack.last != 2 || pack.start != 3 || pack.end != 3 {
			t.Fatalf("%q matched %+v, %v", title, pack, ok)
		}
	}
	q = animeQuery(1, 3)
	for _, title := range []string{
		"Frieren Ep03 (2023)",
		"Frieren Episode 03 (2023)",
	} {
		pack, ok := (release{Title: title}).matchesTitle(q)
		if !ok || pack.first != 1 || pack.last != 1 || pack.start != 3 || pack.end != 3 {
			t.Fatalf("%q matched %+v, %v", title, pack, ok)
		}
	}
}
