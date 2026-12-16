package main

import (
	"bytes"
	"context"
	"encoding/binary"
	"encoding/json"
	"fmt"
	"io"
	"net"
	"os"
	"strings"
	"testing"
	"time"

	"github.com/anacrolix/torrent"
	"github.com/anacrolix/torrent/bencode"
	"github.com/anacrolix/torrent/metainfo"
	"github.com/anacrolix/torrent/storage"
	"vesper/catalog"
)

func TestEngineNeverStartsOnHealth(t *testing.T) {
	var out bytes.Buffer
	run(bytes.NewBufferString("{\"op\":\"health\"}\n"), &out)
	if out.String() != "{\"ok\":true}\n" {
		t.Fatal(out.String())
	}
}

func TestCacheDoesNotWriteNamedFilesOrExceedLimit(t *testing.T) {
	dir := t.TempDir()
	const piece = 1 << 18
	const limit = piece * 4
	info := metainfo.Info{Length: 20 << 30, PieceLength: piece, Pieces: make([]byte, 20*(20<<30)/piece)}
	store, err := (scratch{dir, limit}).OpenTorrent(context.Background(), &info, metainfo.Hash{})
	if err != nil {
		t.Fatal(err)
	}
	for i := 0; i < 48; i++ {
		p := store.Piece(info.Piece(i))
		if _, err := p.WriteAt([]byte{byte(i)}, piece-1); err != nil {
			t.Fatal(err)
		}
		if err := p.MarkComplete(); err != nil {
			t.Fatal(err)
		}
	}
	if store.Piece(info.Piece(0)).Completion().Complete {
		t.Fatal("evicted piece still marked complete")
	}
	last := store.Piece(info.Piece(47)).(cachedPiece)
	stat, err := last.s.file.Stat()
	if err != nil || stat.Size() > limit || len(last.s.byIndex) != 4 {
		t.Fatal("unbounded cache")
	}
	b := make([]byte, 1)
	if n, err := last.ReadAt(b, piece-1); err != nil || n != 1 || b[0] != 47 {
		t.Fatal("missing data")
	}
	if err := store.Close(); err != nil {
		t.Fatal(err)
	}
	if names, _ := os.ReadDir(dir); len(names) != 0 {
		t.Fatal("cache file survived exit")
	}
}

func TestOnlyPublicPeers(t *testing.T) {
	c := settings(t.TempDir())
	if !c.NoDefaultPortForwarding || !c.DisableTrackers || !c.DisableWebseeds || !c.DisableWebtorrent || c.AcceptPeerConnections || !c.NoUpload {
		t.Fatal("network settings")
	}
	for _, ip := range []string{"127.0.0.1", "169.254.169.254", "10.0.1.2", "192.168.0.2", "224.0.0.1", "100.64.0.21", "::1"} {
		if _, blocked := c.IPBlocklist.Lookup(net.ParseIP(ip)); !blocked {
			t.Fatal(ip)
		}
	}
}

func TestKeepAliveWithinReadDeadline(t *testing.T) {
	c := settings(t.TempDir())
	if readTimeout != 12*time.Second {
		t.Fatalf("read timeout %v, want 12s", readTimeout)
	}
	if c.KeepAliveTimeout <= 0 || c.KeepAliveTimeout >= readTimeout || c.KeepAliveTimeout != readTimeout/4 {
		t.Fatalf("keepalive timeout %v, want %v", c.KeepAliveTimeout, readTimeout/4)
	}
}

func TestCacheSelection(t *testing.T) {
	q := catalog.Query{Title: "Круг", Year: 2022, Season: 1, Episode: 4}
	raw := "1234567890123456789012345678901234567890"
	id := catalog.ReleaseID(raw, q)
	picked := choice{catalog.Result{ID: id}, raw, [4]int{1, 1, 1, 10}}
	payload, _ := json.Marshal(picked)
	var decoded choice
	if err := json.Unmarshal(payload, &decoded); err != nil {
		t.Fatal(err)
	}
	row, err := selectRelease(context.Background(), request{Query: q, ID: id, Selection: &decoded})
	if err != nil || row.Hash != raw || row.LastEpisode != 10 {
		t.Fatal("cache miss")
	}
}

type memorySeed []byte
type seedPart struct{ *bytes.Reader }

func (p seedPart) MarkComplete() error    { return nil }
func (p seedPart) MarkNotComplete() error { return nil }
func (p seedPart) Completion() storage.Completion {
	return storage.Completion{Ok: true, Complete: true}
}
func (p seedPart) WriteAt([]byte, int64) (int, error) { return 0, os.ErrPermission }
func (data memorySeed) OpenTorrent(_ context.Context, _ *metainfo.Info, _ metainfo.Hash) (storage.TorrentImpl, error) {
	return storage.TorrentImpl{Piece: func(p metainfo.Piece) storage.PieceImpl {
		return seedPart{bytes.NewReader(data[p.Offset() : p.Offset()+p.Length()])}
	}, Close: func() error { return nil }}, nil
}

func loopbackClient(t *testing.T, store storage.ClientImpl, seed bool) *torrent.Client {
	t.Helper()
	cfg := settings(t.TempDir())
	cfg.NoDHT = true
	cfg.DisablePEX = true
	cfg.DisableUTP = true
	cfg.DisableTrackers = true
	cfg.ListenHost = func(string) string { return "127.0.0.1" }
	cfg.IPBlocklist = nil
	cfg.NoUpload = !seed
	cfg.AcceptPeerConnections = seed
	cfg.Seed = seed
	cfg.DefaultStorage = store
	client, err := torrent.NewClient(cfg)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { client.Close() })
	return client
}

func loopbackReceiver(t *testing.T, mi *metainfo.MetaInfo, data []byte, cache int64) *torrent.Client {
	t.Helper()
	seed := loopbackClient(t, memorySeed(data), true)
	if _, err := seed.AddTorrent(mi); err != nil {
		t.Fatal(err)
	}
	recv := loopbackClient(t, scratch{t.TempDir(), cache}, false)
	film, _ := recv.AddTorrentInfoHash(mi.HashInfoBytes())
	if film.AddClientPeer(seed) == 0 {
		t.Fatal("local peer missing")
	}
	return recv
}

// Keep test readahead well below the receiver scratch cache so readahead pieces
// do not evict each other before verification completes.
func loopbackSource(files []*torrent.File, names []string, sizes []int64, readahead int64) fileSource {
	src := torrentFileSource(files, names, sizes)
	open := src.open
	src.open = func(index int) (fileReader, int64, error) {
		reader, size, err := open(index)
		if err == nil {
			reader.(torrent.Reader).SetReadahead(readahead)
		}
		return reader, size, err
	}
	return src
}

type playbackFrames struct {
	t      *testing.T
	out    *lockedBuffer
	cursor int
}

func (f *playbackFrames) next(timeout time.Duration) []byte {
	f.t.Helper()
	snapshot := f.out.waitFor(f.t, timeout, func(b []byte) bool {
		if len(b) < f.cursor+4 {
			return false
		}
		n := binary.BigEndian.Uint32(b[f.cursor : f.cursor+4])
		return n == ^uint32(0) || len(b) >= f.cursor+4+int(n)
	})
	n := binary.BigEndian.Uint32(snapshot[f.cursor : f.cursor+4])
	if n == ^uint32(0) {
		f.t.Fatalf("read failed at output offset %d", f.cursor)
	}
	frame := append([]byte(nil), snapshot[f.cursor+4:f.cursor+4+int(n)]...)
	f.cursor += 4 + int(n)
	return frame
}

func playbackRead(t *testing.T, lines chan<- string, frames *playbackFrames, offset, length int) []byte {
	t.Helper()
	got := make([]byte, 0, length)
	for len(got) < length {
		lines <- fmt.Sprintf("%d %d", offset+len(got), length-len(got))
		frame := frames.next(30 * time.Second)
		if len(frame) == 0 || len(frame) > length-len(got) {
			t.Fatalf("unexpected frame length %d at offset %d", len(frame), offset+len(got))
		}
		got = append(got, frame...)
	}
	return got
}

// This is a real two-client BitTorrent exchange. Both clients are restricted to
// loopback, with DHT, trackers and LAN discovery off. Only generated bytes cross.
func TestLoopbackPlayback(t *testing.T) {
	const piece = 256 << 10
	data := make([]byte, 6<<20)
	for i := range data {
		data[i] = byte(i*7 + i/231 + 13*(i/piece))
	}
	info := metainfo.Info{Name: "movie.mp4", Length: int64(len(data)), PieceLength: piece}
	if err := info.GeneratePieces(func(metainfo.FileInfo) (io.ReadCloser, error) {
		return io.NopCloser(bytes.NewReader(data)), nil
	}); err != nil {
		t.Fatal(err)
	}
	encoded, err := bencode.Marshal(info)
	if err != nil {
		t.Fatal(err)
	}
	mi := metainfo.MetaInfo{InfoBytes: encoded}
	recv := loopbackReceiver(t, &mi, data, piece*6)
	ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
	defer cancel()
	row := catalog.Result{Hash: mi.HashInfoBytes().HexString()}
	files, names, sizes, err := loadTorrent(ctx, recv, row)
	if err != nil {
		t.Fatal(err)
	}
	src := loopbackSource(files, names, sizes, piece*2)
	points := []int64{0, piece*5 + 4, piece * 19, piece*22 - 777, 45, piece*4 - 900, piece*19 + 15}
	const readLen = 65536
	lines := make(chan string, 4)
	out := newLockedBuffer()
	done := make(chan struct{})
	closed := false
	defer func() {
		if !closed {
			close(lines)
		}
	}()
	in := request{Op: "play", Query: catalog.Query{Title: "Movie"}}
	go func() {
		defer close(done)
		playSession(ctx, cancel, in, row, out, lines, src, time.Second)
	}()
	out.waitFor(t, 30*time.Second, func(b []byte) bool {
		return bytes.IndexByte(b, '\n') >= 0
	})
	snapshot := out.snapshot()
	at := bytes.IndexByte(snapshot, '\n')
	if at < 0 {
		t.Fatalf("missing play reply: %q", snapshot)
	}
	var reply struct {
		Length    int64  `json:"length"`
		Extension string `json:"extension"`
		Error     string `json:"error"`
	}
	if err := json.Unmarshal(snapshot[:at], &reply); err != nil {
		t.Fatal(err)
	}
	if reply.Error != "" {
		t.Fatalf("play failed: %s", reply.Error)
	}
	if reply.Length != int64(len(data)) {
		t.Fatalf("length %d, want %d", reply.Length, len(data))
	}
	if reply.Extension != "" {
		t.Fatalf("old client got extension %q", reply.Extension)
	}
	frames := &playbackFrames{t: t, out: out, cursor: at + 1}
	for _, offset := range points {
		got := playbackRead(t, lines, frames, int(offset), readLen)
		if !bytes.Equal(got, data[offset:offset+readLen]) {
			t.Fatalf("bad bytes at %d", offset)
		}
	}
	if len(out.snapshot()) != frames.cursor {
		t.Fatalf("unexpected extra output: %d bytes", len(out.snapshot())-frames.cursor)
	}
	close(lines)
	closed = true
	waitDone(t, done, 5*time.Second)
	if len(out.snapshot()) != frames.cursor {
		t.Fatal("output changed after input closed")
	}
}

func TestLoopbackEpisodeVersionsChoice(t *testing.T) {
	const piece = 256 << 10
	const versionSize = 2 << 20
	makeData := func(marker byte, size int) []byte {
		data := make([]byte, size)
		for i := range data {
			data[i] = byte(i*7+i/231+13*(i/piece)) ^ marker
		}
		return data
	}
	versionA := makeData(0x3c, versionSize)
	versionB := makeData(0xa5, versionSize)
	specs := []struct {
		path []string
		data []byte
	}{
		{[]string{"Season 2", "Show.S02E02.mkv"}, makeData(0x11, 600<<10)},
		{[]string{"Season 2", "Show.S02E03.srt"}, []byte("1\n00:00:01,000 --> 00:00:02,000\nsubtitle\n")},
		{[]string{"Season 2", "Show.S02E03.sample.mkv"}, makeData(0x33, piece)},
		{[]string{"Season 2", "Show.S02E03.720p.mkv"}, versionA},
		{[]string{"Season 2", "Show.S02E03.1080p.mkv"}, versionB},
		{[]string{"Season 2", "Show.S02E04.mkv"}, makeData(0x22, 600<<10)},
		{[]string{"Season 2", "Show.S02E03.ass"}, []byte("[Script Info]\nTitle: synthetic\n")},
	}
	info := metainfo.Info{Name: "Show", PieceLength: piece}
	contents := make(map[string][]byte, len(specs))
	var seedData []byte
	for _, spec := range specs {
		info.Files = append(info.Files, metainfo.FileInfo{Path: spec.path, Length: int64(len(spec.data))})
		contents[strings.Join(spec.path, "/")] = spec.data
		seedData = append(seedData, spec.data...)
	}
	if err := info.GeneratePieces(func(fi metainfo.FileInfo) (io.ReadCloser, error) {
		data, ok := contents[strings.Join(fi.Path, "/")]
		if !ok {
			return nil, fmt.Errorf("unknown file %q", fi.Path)
		}
		return io.NopCloser(bytes.NewReader(data)), nil
	}); err != nil {
		t.Fatal(err)
	}
	encoded, err := bencode.Marshal(info)
	if err != nil {
		t.Fatal(err)
	}
	mi := metainfo.MetaInfo{InfoBytes: encoded}
	recv := loopbackReceiver(t, &mi, seedData, piece*24)
	ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
	defer cancel()
	row := catalog.Result{Hash: mi.HashInfoBytes().HexString()}
	files, names, sizes, err := loadTorrent(ctx, recv, row)
	if err != nil {
		t.Fatal(err)
	}
	if len(names) != len(specs) {
		t.Fatalf("loaded %d files, want %d", len(names), len(specs))
	}
	versionData := make(map[string][]byte)
	for _, name := range names {
		switch {
		case strings.HasSuffix(name, "Show.S02E03.720p.mkv"):
			versionData[name] = versionA
		case strings.HasSuffix(name, "Show.S02E03.1080p.mkv"):
			versionData[name] = versionB
		}
	}
	if len(versionData) != 2 {
		t.Fatalf("missing version files in %q", names)
	}
	q := catalog.Query{Title: "Show", Season: 2, Episode: 3}
	if _, err := catalog.Select(names, sizes, q, row); err == nil {
		t.Fatal("expected ambiguous selection before file choice")
	}
	src := torrentFileSource(files, names, sizes)
	lines := make(chan string, 4)
	out := newLockedBuffer()
	done := make(chan struct{})
	closed := false
	defer func() {
		if !closed {
			close(lines)
		}
	}()
	in := request{Op: "play", Query: q, AllowFileChoice: true}
	go func() {
		defer close(done)
		playSession(ctx, cancel, in, row, out, lines, src, time.Minute)
	}()
	offerBytes := out.waitFor(t, 30*time.Second, func(b []byte) bool {
		return bytes.IndexByte(b, '\n') >= 0
	})
	firstEnd := bytes.IndexByte(offerBytes, '\n')
	var offer episodeChoice
	if err := json.Unmarshal(offerBytes[:firstEnd], &offer); err != nil {
		t.Fatalf("offer %q: %v", offerBytes[:firstEnd], err)
	}
	if offer.Error != "episode" || len(offer.Files) != 2 {
		t.Fatalf("offer %+v, want two S02E03 versions", offer)
	}
	seen := make(map[string]bool)
	for _, file := range offer.Files {
		data, ok := versionData[file.Name]
		if !ok || seen[file.Name] {
			t.Fatalf("unexpected offered file %+v", file)
		}
		if file.Index <= 0 || file.Index >= len(names) || names[file.Index] != file.Name ||
			sizes[file.Index] != file.Size || file.Size != int64(len(data)) {
			t.Fatalf("offered file %+v is not a real non-zero torrent index", file)
		}
		seen[file.Name] = true
	}
	picked, other := offer.Files[1], offer.Files[0]
	lines <- fmt.Sprintf(`{"fileIndex":%d}`, picked.Index)
	out.waitFor(t, 10*time.Second, func(b []byte) bool {
		first := bytes.IndexByte(b, '\n')
		return first >= 0 && bytes.IndexByte(b[first+1:], '\n') >= 0
	})
	snapshot := out.snapshot()
	firstEnd = bytes.IndexByte(snapshot, '\n')
	secondEnd := firstEnd + 1 + bytes.IndexByte(snapshot[firstEnd+1:], '\n')
	var reply struct {
		Length    int64  `json:"length"`
		Extension string `json:"extension"`
		Error     string `json:"error"`
	}
	if err := json.Unmarshal(snapshot[firstEnd+1:secondEnd], &reply); err != nil {
		t.Fatal(err)
	}
	if reply.Error != "" || reply.Length != picked.Size || reply.Extension != ".mkv" {
		t.Fatalf("choice reply %+v, want length %d extension .mkv", reply, picked.Size)
	}
	bodyStart := secondEnd + 1
	if len(snapshot) != bodyStart {
		t.Fatalf("unexpected output after length reply: %q", snapshot[bodyStart:])
	}
	frames := &playbackFrames{t: t, out: out, cursor: bodyStart}
	reads := []struct{ offset, length int }{
		{0, 4096},
		{piece - 1000, 8192},
		{777, 2048},
		{versionSize - 5000, 4096},
		{33, 512},
	}
	expectedData := versionData[picked.Name]
	otherData := versionData[other.Name]
	for _, read := range reads {
		want := expectedData[read.offset : read.offset+read.length]
		alt := otherData[read.offset : read.offset+read.length]
		if bytes.Equal(want, alt) {
			t.Fatalf("synthetic versions do not differ at %d", read.offset)
		}
		got := playbackRead(t, lines, frames, read.offset, read.length)
		if !bytes.Equal(got, want) || bytes.Equal(got, alt) {
			t.Fatalf("read at %d matched the wrong version", read.offset)
		}
	}
	if len(out.snapshot()) != frames.cursor {
		t.Fatalf("unexpected extra output: %d bytes", len(out.snapshot())-frames.cursor)
	}
	close(lines)
	closed = true
	waitDone(t, done, 5*time.Second)
	if len(out.snapshot()) != frames.cursor {
		t.Fatal("output changed after input closed")
	}
}
