package main

import (
	"bufio"
	"context"
	"encoding/json"
	"errors"
	"io"
	"log"
	"log/slog"
	"os"
	"runtime"
	"runtime/debug"
	"time"

	"github.com/anacrolix/torrent"
	"vesper/catalog"
)

// A result only lives on a private anonymous pipe and in the in-memory search
// cache. The Android bookmark stores its opaque id, never a tracker URL.
type choice struct {
	catalog.Result
	Key  string `json:"key"`
	Span [4]int `json:"span"`
}
type request struct {
	Op        string
	Origin    string
	Query     catalog.Query
	ID        string
	Selection *choice
}

func selectRelease(ctx context.Context, in request) (catalog.Result, error) {
	if cached := in.Selection; cached != nil && cached.ID == in.ID && len(cached.Key) == 40 && catalog.ReleaseID(cached.Key, in.Query) == in.ID {
		row := cached.Result
		row.Hash = cached.Key
		row.FirstSeason, row.LastSeason, row.FirstEpisode, row.LastEpisode = cached.Span[0], cached.Span[1], cached.Span[2], cached.Span[3]
		return row, nil
	}
	rows, err := catalog.Search(ctx, in.Origin, in.Query)
	if err != nil {
		return catalog.Result{}, errors.New("network")
	}
	for _, row := range rows {
		if row.ID == in.ID {
			return row, nil
		}
	}
	return catalog.Result{}, errors.New("unavailable")
}

func run(input io.Reader, out io.Writer) {
	scanner := bufio.NewScanner(input)
	var in request
	reply := json.NewEncoder(out)
	fail := func(code string) { _ = reply.Encode(map[string]string{"error": code}) }
	if !scanner.Scan() || json.Unmarshal(scanner.Bytes(), &in) != nil {
		fail("generic")
		return
	}
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	switch in.Op {
	case "health":
		_ = reply.Encode(map[string]bool{"ok": true})
	case "search":
		rows, report, err := catalog.SearchAll(ctx, in.Origin, in.Query)
		if err != nil {
			fail("network")
			return
		}
		results := make([]choice, 0, len(rows))
		for _, row := range rows {
			results = append(results, choice{row, row.Hash, [4]int{row.FirstSeason, row.LastSeason, row.FirstEpisode, row.LastEpisode}})
		}
		_ = reply.Encode(map[string]any{"results": results, "sources": report})
	case "play":
		reads := commands(ctx, scanner, cancel)
		row, err := selectRelease(ctx, in)
		if err != nil {
			fail(err.Error())
			return
		}
		if ctx.Err() != nil {
			return
		}
		client, err := torrent.NewClient(settings("."))
		if err != nil {
			fail("generic")
			return
		}
		defer client.Close()
		wait, stop := context.WithTimeout(ctx, 47*time.Second)
		reader, length, err := openMovie(wait, client, in.Query, row)
		stop()
		if err != nil {
			fail(err.Error())
			return
		}
		defer reader.Close()
		if reply.Encode(map[string]int64{"length": length}) != nil {
			return
		}
		serve(ctx, reads, out, reader, length)
	default:
		fail("generic")
	}
}
func main() {
	runtime.GOMAXPROCS(2)
	debug.SetMemoryLimit(72 << 20)
	log.SetOutput(io.Discard)
	slog.SetDefault(slog.New(slog.NewTextHandler(io.Discard, nil)))
	run(os.Stdin, os.Stdout)
}
