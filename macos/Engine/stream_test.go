package main

import (
	"bytes"
	"context"
	"encoding/json"
	"io"
	"net/http"
	"testing"
	"time"
)

func TestMacRanges(t *testing.T) {
	for _, ext := range []string{".mp4", ".mkv", ".avi", ".webm"} {
		t.Run(ext, func(t *testing.T) { checkRanges(t, ext) })
	}
}
func checkRanges(t *testing.T, ext string) {
	ctx, stop := context.WithTimeout(context.Background(), 8*time.Second)
	defer stop()
	r, w := io.Pipe()
	defer r.Close()
	payload := bytes.Repeat([]byte("vesper."), 50000)
	go func() {
		defer w.Close()
		stream(ctx, w, memReader{bytes.NewReader(payload)}, int64(len(payload)), ext)
	}()
	var reply struct{ URL, Error string }
	if err := json.NewDecoder(r).Decode(&reply); err != nil {
		t.Fatal(err)
	}
	if reply.URL == "" {
		t.Fatalf("local stream failed: %s", reply.Error)
	}
	for _, test := range []struct {
		span       string
		start, end int
	}{{"bytes=0-1", 0, 2}, {"bytes=-400", len(payload) - 400, len(payload)}, {"bytes=35-200034", 35, 200035}} {
		req, _ := http.NewRequestWithContext(ctx, "GET", reply.URL, nil)
		req.Header.Set("Range", test.span)
		res, err := http.DefaultClient.Do(req)
		if err != nil {
			t.Fatal(err)
		}
		data, err := io.ReadAll(res.Body)
		res.Body.Close()
		if err != nil || res.StatusCode != 206 || !bytes.Equal(data, payload[test.start:test.end]) {
			t.Fatal("range", test.span, err)
		}
	}
}
