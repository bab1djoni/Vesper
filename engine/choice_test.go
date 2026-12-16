package main

import (
	"bufio"
	"bytes"
	"context"
	"encoding/binary"
	"encoding/json"
	"fmt"
	"io"
	"strings"
	"sync"
	"testing"
	"time"

	"vesper/catalog"
)

type memReader struct {
	*bytes.Reader
}

func (memReader) SetContext(context.Context) {}
func (memReader) Close() error               { return nil }

type lockedBuffer struct {
	mu      sync.Mutex
	data    []byte
	changed chan struct{}
}

func newLockedBuffer() *lockedBuffer {
	return &lockedBuffer{changed: make(chan struct{}, 1)}
}

func (b *lockedBuffer) Write(p []byte) (int, error) {
	b.mu.Lock()
	b.data = append(b.data, p...)
	b.mu.Unlock()
	select {
	case b.changed <- struct{}{}:
	default:
	}
	return len(p), nil
}

func (b *lockedBuffer) snapshot() []byte {
	b.mu.Lock()
	defer b.mu.Unlock()
	return append([]byte(nil), b.data...)
}

func (b *lockedBuffer) waitFor(t *testing.T, timeout time.Duration, ready func([]byte) bool) []byte {
	t.Helper()
	deadline := time.Now().Add(timeout)
	for {
		data := b.snapshot()
		if ready(data) {
			return data
		}
		left := time.Until(deadline)
		if left <= 0 {
			t.Fatalf("timeout waiting for engine output, got %q", data)
		}
		select {
		case <-b.changed:
		case <-time.After(min(left, 20*time.Millisecond)):
		}
	}
}

func waitDone(t *testing.T, done <-chan struct{}, timeout time.Duration) {
	t.Helper()
	select {
	case <-done:
	case <-time.After(timeout):
		t.Fatal("engine session did not finish")
	}
}

func splitLines(t *testing.T, data []byte, count int) ([][]byte, []byte) {
	t.Helper()
	var lines [][]byte
	rest := data
	for i := 0; i < count; i++ {
		at := bytes.IndexByte(rest, '\n')
		if at < 0 {
			t.Fatalf("missing line %d in %q", i, data)
		}
		lines = append(lines, rest[:at])
		rest = rest[at+1:]
	}
	return lines, rest
}

func fakeSource(paths []string, sizes []int64, files map[int][]byte) (fileSource, *int) {
	opened := -1
	src := fileSource{
		names: paths,
		sizes: sizes,
		open: func(index int) (fileReader, int64, error) {
			opened = index
			data, ok := files[index]
			if !ok || int64(len(data)) != sizes[index] {
				return nil, 0, fmt.Errorf("bad fake file %d", index)
			}
			return memReader{bytes.NewReader(data)}, sizes[index], nil
		},
	}
	return src, &opened
}

func TestPlayFileChoiceProtocol(t *testing.T) {
	paths := []string{"Show/extras/trailer.mkv", "Show/Episode 1.mkv", "Show/cover.jpg", "Show/Episode 2.mkv"}
	data1 := bytes.Repeat([]byte("A"), 20)
	data3 := []byte("EpisodeTwoContents")
	sizes := []int64{100, int64(len(data1)), 50, int64(len(data3))}
	src, opened := fakeSource(paths, sizes, map[int][]byte{1: data1, 3: data3})
	var gotPaths []string
	var gotSizes []int64
	candidates := func(p []string, s []int64, q catalog.Query, row catalog.Result) []int {
		gotPaths, gotSizes = p, s
		return []int{1, 3}
	}
	q := catalog.Query{Title: "Show", Season: 1, Episode: 4}
	in := request{Op: "play", Query: q, AllowFileChoice: true}
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	lines := make(chan string, 4)
	lines <- `{"fileIndex":3}`
	lines <- "0 4"
	out := newLockedBuffer()
	done := make(chan struct{})
	go func() {
		defer close(done)
		playSessionWithCandidates(ctx, cancel, in, catalog.Result{}, out, lines, src, time.Second, candidates)
	}()
	data := out.waitFor(t, time.Second, func(b []byte) bool {
		return len(b) >= 4 && bytes.Count(b, []byte{'\n'}) >= 2 && len(b) >= bytes.IndexByte(b, '\n')+1+len(`{"length":18,"extension":".mkv"}`)+1+4+4
	})
	close(lines)
	waitDone(t, done, time.Second)

	if len(gotPaths) != len(paths) || len(gotSizes) != len(sizes) {
		t.Fatal("candidate arguments not forwarded")
	}
	linesOut, rest := splitLines(t, data, 2)
	if string(linesOut[0]) != `{"error":"episode","files":[{"index":1,"name":"Show/Episode 1.mkv","size":20},{"index":3,"name":"Show/Episode 2.mkv","size":18}]}` {
		t.Fatalf("unexpected offer %s", linesOut[0])
	}
	if string(linesOut[1]) != `{"length":18,"extension":".mkv"}` {
		t.Fatalf("unexpected play reply %s", linesOut[1])
	}
	if len(rest) < 4+4 || binary.BigEndian.Uint32(rest[:4]) != 4 || string(rest[4:8]) != "Epis" {
		t.Fatalf("unexpected frame %q", rest)
	}
	if *opened != 3 {
		t.Fatalf("opened %d, want 3", *opened)
	}
}

func TestPlayFileChoiceErrors(t *testing.T) {
	paths := []string{"Show/a.mkv", "Show/b.mkv"}
	src, opened := fakeSource(paths, []int64{10, 10}, map[int][]byte{0: []byte("0123456789"), 1: []byte("abcdefghij")})
	candidates := func([]string, []int64, catalog.Query, catalog.Result) []int { return []int{0, 1} }
	in := request{Op: "play", Query: catalog.Query{Title: "Show", Season: 1, Episode: 1}, AllowFileChoice: true}

	invalid := []string{
		`{}`,
		`{"fileIndex":null}`,
		`{"fileIndex":"0"}`,
		`{"fileIndex":0.5}`,
		`{"fileIndex":0.0}`,
		`{"fileIndex":true}`,
		`{"FileIndex":0}`,
		`{"fileIndex":0,"fileIndex":0}`,
		`{"fileIndex":-1}`,
		`{"fileIndex":2}`,
		`{"fileIndex":0,"extra":1}`,
		`{"fileIndex":0} {"fileIndex":0}`,
		`{"fileIndex":0`,
		`null`,
		`[]`,
		`garbage`,
	}
	for _, line := range invalid {
		lines := make(chan string, 1)
		lines <- line
		var out bytes.Buffer
		ctx, cancel := context.WithCancel(context.Background())
		playSessionWithCandidates(ctx, cancel, in, catalog.Result{}, &out, lines, src, time.Second, candidates)
		cancel()
		parts := strings.Split(strings.TrimSuffix(out.String(), "\n"), "\n")
		if len(parts) != 2 || !strings.HasPrefix(parts[0], `{"error":"episode","files":[`) || parts[1] != `{"error":"episode"}` {
			t.Fatalf("%s => %q", line, out.String())
		}
		if *opened != -1 {
			t.Fatalf("%s opened a file", line)
		}
	}

	lines := make(chan string)
	var out bytes.Buffer
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	started := time.Now()
	playSessionWithCandidates(ctx, cancel, in, catalog.Result{}, &out, lines, src, 25*time.Millisecond, candidates)
	if time.Since(started) > 2*time.Second {
		t.Fatal("choice timeout took too long")
	}
	parts := strings.Split(strings.TrimSuffix(out.String(), "\n"), "\n")
	if len(parts) != 2 || !strings.HasPrefix(parts[0], `{"error":"episode","files":[`) || parts[1] != `{"error":"episode"}` {
		t.Fatalf("timeout => %q", out.String())
	}
	if *opened != -1 {
		t.Fatal("timeout opened a file")
	}
}

func TestPlayFileChoiceNoCandidates(t *testing.T) {
	src, opened := fakeSource([]string{"Show/a.mkv"}, []int64{5}, map[int][]byte{0: []byte("12345")})
	candidates := func([]string, []int64, catalog.Query, catalog.Result) []int { return nil }
	lines := make(chan string)
	var out bytes.Buffer
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	in := request{Op: "play", Query: catalog.Query{Title: "Show", Season: 1, Episode: 1}, AllowFileChoice: true}
	playSessionWithCandidates(ctx, cancel, in, catalog.Result{}, &out, lines, src, time.Second, candidates)
	if out.String() != "{\"error\":\"episode\"}\n" || *opened != -1 {
		t.Fatalf("no candidates => %q", out.String())
	}
}

func TestPlayFileChoiceNameSafetyAndLimits(t *testing.T) {
	long := strings.Repeat("a", 513) + ".mkv"
	okLong := strings.Repeat("я", 512)
	paths := []string{
		`folder\file.mkv`,
		`../escape.mkv`,
		`/abs.mkv`,
		`C:\drive.mkv`,
		`folder/../escape.mkv`,
		"bad\x00name.mkv",
		long,
		`folder/файл.mkv`,
		okLong,
		"folder/line\nbreak.mkv",
		".",
		"folder//double.mkv",
	}
	sizes := make([]int64, len(paths))
	for i := range sizes {
		sizes[i] = int64(i + 1)
	}
	candidates := make([]int, len(paths))
	for i := range candidates {
		candidates[i] = i
	}
	got := offeredFiles(paths, sizes, candidates)
	want := []offeredFile{
		{0, "folder/file.mkv", 1},
		{7, "folder/файл.mkv", 8},
		{8, okLong, 9},
		{11, "folder//double.mkv", 12},
	}
	if len(got) != len(want) {
		t.Fatalf("offered %v, want %v", got, want)
	}
	for i := range want {
		if got[i] != want[i] {
			t.Fatalf("offered[%d] = %+v, want %+v", i, got[i], want[i])
		}
	}

	paths = make([]string, 2049)
	sizes = make([]int64, 2049)
	candidates = make([]int, 2049)
	for i := range paths {
		paths[i] = fmt.Sprintf("folder/file%d.mkv", i)
		sizes[i] = int64(i + 1)
		candidates[i] = i
	}
	if offeredFiles(paths, sizes, candidates) != nil {
		t.Fatal("more than 2048 candidates must not be truncated")
	}
	if got := offeredFiles(paths[:2048], sizes[:2048], candidates[:2048]); len(got) != 2048 {
		t.Fatalf("offered %d candidates, want 2048", len(got))
	}
	if payload, ok := episodePayload(got); !ok || len(payload) >= maxChoiceReply {
		t.Fatalf("2048 short candidates should fit: ok=%v len=%d", ok, len(payload))
	}

	longPaths := make([]string, 600)
	longSizes := make([]int64, 600)
	longCandidates := make([]int, 600)
	for i := range longPaths {
		longPaths[i] = "folder/" + strings.Repeat("x", 500) + ".mkv"
		longSizes[i] = 10
		longCandidates[i] = i
	}
	big := offeredFiles(longPaths, longSizes, longCandidates)
	if big == nil {
		t.Fatal("expected 600 valid names")
	}
	if _, ok := episodePayload(big); ok {
		t.Fatal("reply over 256KiB must not be sent or truncated")
	}
}

func TestPlayFileChoiceOversizedReplyFallsBackToEpisode(t *testing.T) {
	n := 600
	paths := make([]string, n)
	sizes := make([]int64, n)
	candidates := make([]int, n)
	for i := range paths {
		paths[i] = "folder/" + strings.Repeat("x", 500) + ".mkv"
		sizes[i] = 10
		candidates[i] = i
	}
	opened := -1
	src := fileSource{names: paths, sizes: sizes, open: func(index int) (fileReader, int64, error) {
		opened = index
		return memReader{bytes.NewReader([]byte("0123456789"))}, 10, nil
	}}
	lines := make(chan string)
	var out bytes.Buffer
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	in := request{Op: "play", Query: catalog.Query{Title: "Show", Season: 1, Episode: 1}, AllowFileChoice: true}
	playSessionWithCandidates(ctx, cancel, in, catalog.Result{}, &out, lines, src, time.Second, func([]string, []int64, catalog.Query, catalog.Result) []int { return candidates })
	if out.String() != "{\"error\":\"episode\"}\n" || opened != -1 {
		t.Fatalf("oversized fallback => %q", out.String())
	}
}

func TestVideoExtensionAllowlist(t *testing.T) {
	cases := map[string]string{
		"Show/Episode 1.MKV": ".mkv",
		"Show/Episode 1.mp4": ".mp4",
		`Show\Episode 1.MP4`: ".mp4",
		"Show/file.m2ts":     ".m2ts",
		"Show/file.mkv.part": "",
		"Show/file.exe":      "",
		"Show/file":          "",
		"Show/file. ":        "",
		"Show/.mkv":          ".mkv",
		`C:\Show\Clip.WEBM`:  ".webm",
	}
	for name, want := range cases {
		if got := videoExtension(name); got != want {
			t.Fatalf("videoExtension(%q) = %q, want %q", name, got, want)
		}
	}
}

func TestPlayReadyExtensionAutoAndOldClient(t *testing.T) {
	data := []byte("0123456789")
	paths := []string{"Movie (2020)/Movie.M2TS"}
	for _, tc := range []struct {
		name            string
		allowFileChoice bool
		want            string
	}{
		{"choice-enabled", true, `{"length":10,"extension":".m2ts"}`},
		{"old-client", false, `{"length":10}`},
	} {
		t.Run(tc.name, func(t *testing.T) {
			src, opened := fakeSource(paths, []int64{int64(len(data))}, map[int][]byte{0: data})
			lines := make(chan string, 2)
			lines <- "0 5"
			out := newLockedBuffer()
			done := make(chan struct{})
			ctx, cancel := context.WithCancel(context.Background())
			defer cancel()
			in := request{Op: "play", Query: catalog.Query{Title: "Movie"}, AllowFileChoice: tc.allowFileChoice}
			go func() {
				defer close(done)
				playSession(ctx, cancel, in, catalog.Result{}, out, lines, src, time.Second)
			}()
			reply := []byte(tc.want + "\n")
			got := out.waitFor(t, time.Second, func(b []byte) bool { return len(b) >= len(reply)+4+5 })
			close(lines)
			waitDone(t, done, time.Second)
			if string(got[:len(reply)]) != string(reply) {
				t.Fatalf("reply %q, want %q", got[:len(reply)], reply)
			}
			if *opened != 0 {
				t.Fatalf("opened %d, want 0", *opened)
			}
		})
	}
}

func TestPlayReadyExtensionUsesSelectedFile(t *testing.T) {
	paths := []string{"Show/first.mkv", "Show/second.MP4", "Show/third.exe"}
	data1 := []byte("01234567890123456789")
	data2 := []byte("abcdefghijklmnopqrstuvwxyz1234")
	sizes := []int64{int64(len(data1)), int64(len(data1)), int64(len(data2))}
	src, opened := fakeSource(paths, sizes, map[int][]byte{1: data1, 2: data2})
	candidates := func([]string, []int64, catalog.Query, catalog.Result) []int { return []int{0, 1, 2} }
	for _, tc := range []struct {
		name  string
		pick  int
		reply string
		data  []byte
	}{
		{"selected-mp4", 1, `{"length":20,"extension":".mp4"}`, data1},
		{"unknown-extension-omitted", 2, `{"length":30}`, data2},
	} {
		t.Run(tc.name, func(t *testing.T) {
			lines := make(chan string, 4)
			lines <- fmt.Sprintf(`{"fileIndex":%d}`, tc.pick)
			lines <- "0 4"
			out := newLockedBuffer()
			done := make(chan struct{})
			ctx, cancel := context.WithCancel(context.Background())
			defer cancel()
			in := request{Op: "play", Query: catalog.Query{Title: "Show", Season: 1, Episode: 1}, AllowFileChoice: true}
			go func() {
				defer close(done)
				playSessionWithCandidates(ctx, cancel, in, catalog.Result{}, out, lines, src, time.Second, candidates)
			}()
			got := out.waitFor(t, time.Second, func(b []byte) bool {
				first := bytes.IndexByte(b, '\n')
				if first < 0 {
					return false
				}
				second := bytes.IndexByte(b[first+1:], '\n')
				return second >= 0 && len(b) >= first+1+second+1+4+4
			})
			close(lines)
			waitDone(t, done, time.Second)
			first := bytes.IndexByte(got, '\n')
			second := first + 1 + bytes.IndexByte(got[first+1:], '\n')
			if string(got[first+1:second]) != tc.reply {
				t.Fatalf("reply %q, want %q", got[first+1:second], tc.reply)
			}
			body := got[second+1 : second+1+4+4]
			if binary.BigEndian.Uint32(body[:4]) != 4 || string(body[4:]) != string(tc.data[:4]) {
				t.Fatalf("frame %q", body)
			}
			if *opened != tc.pick {
				t.Fatalf("opened %d, want %d", *opened, tc.pick)
			}
		})
	}
}

func TestParseFileChoiceStrict(t *testing.T) {
	allowed := map[int]bool{0: true, 2: true}
	valid := map[string]int{
		`{"fileIndex":0}`:       0,
		`{"fileIndex":2}`:       2,
		` { "fileIndex" : 2 } `: 2,
	}
	for line, want := range valid {
		got, ok := parseFileChoice(line, allowed)
		if !ok || got != want {
			t.Fatalf("%s => %d, %v", line, got, ok)
		}
	}
	invalid := []string{
		`{}`, `{"fileIndex":null}`, `{"fileIndex":1}`, `{"fileIndex":-1}`,
		`{"fileIndex":"0"}`, `{"fileIndex":0.0}`, `{"fileIndex":0,"x":1}`,
		`{"FileIndex":0}`, `{"fileindex":0}`, `{"fileIndex":0,"fileIndex":0}`,
		`{"fileIndex":0}{"fileIndex":0}`, `{"fileIndex":0} junk`, `null`, `[]`, ``,
	}
	for _, line := range invalid {
		if got, ok := parseFileChoice(line, allowed); ok {
			t.Fatalf("%s accepted as %d", line, got)
		}
	}
}

func TestPlayFileChoiceCancellationOnInputEOF(t *testing.T) {
	paths := []string{"Show/a.mkv", "Show/b.mkv"}
	src, opened := fakeSource(paths, []int64{10, 10}, map[int][]byte{0: []byte("0123456789"), 1: []byte("abcdefghij")})
	candidates := func([]string, []int64, catalog.Query, catalog.Result) []int { return []int{0, 1} }
	inPipeR, inPipeW := io.Pipe()
	scanner := bufio.NewScanner(inPipeR)
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	lines := inputLines(ctx, scanner, cancel)
	out := newLockedBuffer()
	done := make(chan struct{})
	in := request{Op: "play", Query: catalog.Query{Title: "Show", Season: 1, Episode: 1}, AllowFileChoice: true}
	go func() {
		defer close(done)
		playSessionWithCandidates(ctx, cancel, in, catalog.Result{}, out, lines, src, time.Minute, candidates)
	}()
	out.waitFor(t, time.Second, func(b []byte) bool { return bytes.Count(b, []byte{'\n'}) >= 1 })
	if err := inPipeW.Close(); err != nil {
		t.Fatal(err)
	}
	waitDone(t, done, time.Second)
	if ctx.Err() == nil {
		t.Fatal("EOF did not cancel context")
	}
	data := out.snapshot()
	if bytes.Count(data, []byte{'\n'}) != 1 || !bytes.HasPrefix(data, []byte(`{"error":"episode","files":[`)) {
		t.Fatalf("cancellation wrote unexpected output %q", data)
	}
	if *opened != -1 {
		t.Fatal("cancellation opened a file")
	}
}

func TestCommandsInvalidLineCancels(t *testing.T) {
	paths := []string{"Movie/Movie.mkv"}
	data := []byte("0123456789")
	src, opened := fakeSource(paths, []int64{int64(len(data))}, map[int][]byte{0: data})
	lines := make(chan string, 1)
	lines <- "not a segment"
	var out bytes.Buffer
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	in := request{Op: "play", Query: catalog.Query{Title: "Movie"}}
	playSession(ctx, cancel, in, catalog.Result{}, &out, lines, src, time.Second)
	if *opened != 0 || out.String() != "{\"length\":10}\n" {
		t.Fatalf("play reply %q opened %d", out.String(), *opened)
	}
	if ctx.Err() == nil {
		t.Fatal("invalid read command did not cancel")
	}
}

func TestAndroidOldBehaviorDoesNotOfferFiles(t *testing.T) {
	paths := []string{"Show/a.mkv", "Show/b.mkv"}
	src, opened := fakeSource(paths, []int64{10, 10}, map[int][]byte{0: []byte("0123456789"), 1: []byte("abcdefghij")})
	calls := 0
	candidates := func([]string, []int64, catalog.Query, catalog.Result) []int {
		calls++
		return []int{0, 1}
	}
	lines := make(chan string, 1)
	lines <- `{"fileIndex":0}`
	var out bytes.Buffer
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	in := request{Op: "play", Query: catalog.Query{Title: "Show", Season: 1, Episode: 1}}
	playSessionWithCandidates(ctx, cancel, in, catalog.Result{}, &out, lines, src, time.Second, candidates)
	if out.String() != "{\"error\":\"episode\"}\n" || calls != 0 || *opened != -1 || len(lines) != 1 {
		t.Fatalf("old behavior => %q calls=%d opened=%d queued=%d", out.String(), calls, *opened, len(lines))
	}

	in.AllowFileChoice = true
	in.Query = catalog.Query{Title: "Movie"}
	out.Reset()
	playSessionWithCandidates(ctx, cancel, in, catalog.Result{}, &out, lines, src, time.Second, candidates)
	if out.String() != "{\"error\":\"episode\"}\n" || calls != 0 || *opened != -1 || len(lines) != 1 {
		t.Fatalf("movie behavior => %q calls=%d opened=%d queued=%d", out.String(), calls, *opened, len(lines))
	}
}

func TestOldPlaybackPathWithoutChoiceStillServes(t *testing.T) {
	data := []byte("HelloWorld")
	paths := []string{"Movie (2020)/Movie.mkv"}
	src, opened := fakeSource(paths, []int64{int64(len(data))}, map[int][]byte{0: data})
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	lines := make(chan string, 2)
	lines <- "0 5"
	out := newLockedBuffer()
	done := make(chan struct{})
	in := request{Op: "play", Query: catalog.Query{Title: "Movie"}}
	go func() {
		defer close(done)
		playSession(ctx, cancel, in, catalog.Result{}, out, lines, src, time.Second)
	}()
	reply := []byte("{\"length\":10}\n")
	want := len(reply) + 4 + 5
	got := out.waitFor(t, time.Second, func(b []byte) bool { return len(b) >= want })
	close(lines)
	waitDone(t, done, time.Second)
	if string(got[:len(reply)]) != string(reply) {
		t.Fatalf("reply %q", got[:len(reply)])
	}
	frame := got[len(reply):want]
	if binary.BigEndian.Uint32(frame[:4]) != 5 || string(frame[4:]) != "Hello" {
		t.Fatalf("frame %q", frame)
	}
	if *opened != 0 {
		t.Fatalf("opened %d", *opened)
	}
}

func TestPlayRequestAllowFileChoiceJSON(t *testing.T) {
	var in request
	if err := json.Unmarshal([]byte(`{"op":"play","allowFileChoice":true}`), &in); err != nil {
		t.Fatal(err)
	}
	if in.Op != "play" || !in.AllowFileChoice {
		t.Fatalf("decoded %+v", in)
	}
	var legacy request
	if err := json.Unmarshal([]byte(`{"op":"play"}`), &legacy); err != nil {
		t.Fatal(err)
	}
	if legacy.AllowFileChoice {
		t.Fatal("missing allowFileChoice must stay false")
	}
}
