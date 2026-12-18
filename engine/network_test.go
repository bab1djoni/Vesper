package main

import (
	"bytes"
	"context"
	"crypto/sha1"
	"io"
	"os"
	"testing"

	"github.com/anacrolix/torrent/metainfo"
)

// The reference file supplies the expected result only. The session gets
// just its info hash, so the test exercises DHT, ut_metadata and piece reads.
func TestPublicTorrent(t *testing.T) {
	path := os.Getenv("VESPER_TEST_TORRENT")
	if path == "" {
		t.Skip("set VESPER_TEST_TORRENT to a public test torrent")
	}
	mi, err := metainfo.LoadFromFile(path)
	if err != nil {
		t.Fatal(err)
	}
	info, err := mi.UnmarshalInfo()
	if err != nil || len(info.Files) != 0 || info.Length < info.PieceLength || info.PieceLength <= 0 || len(info.Pieces) < 20 {
		t.Fatal("expected a single-file v1 torrent")
	}
	s, err := openTorrent(mi.HashInfoBytes().HexString())
	if err != nil {
		t.Fatal(err)
	}
	defer s.Close()
	ctx, cancel := context.WithTimeout(context.Background(), metadataTimeout)
	defer cancel()
	src, err := s.source(ctx)
	if err != nil {
		t.Fatal(err)
	}
	r, size, err := src.open(0)
	if err != nil || size != info.Length {
		t.Fatalf("metadata mismatch: %v", err)
	}
	defer r.Close()
	read, stop := context.WithTimeout(context.Background(), readTimeout)
	defer stop()
	r.SetContext(read)
	h := sha1.New()
	if _, err := io.CopyN(h, r, info.PieceLength); err != nil {
		t.Fatal(err)
	}
	if !bytes.Equal(h.Sum(nil), info.Pieces[:20]) {
		t.Fatal("unexpected first piece")
	}
}
