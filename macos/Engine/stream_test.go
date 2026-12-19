package main

import (
	"bytes"
	"context"
	"encoding/json"
	"io"
	"net/http"
	"os"
	"os/exec"
	"strings"
	"testing"
	"time"
)

func TestMacRanges(t *testing.T) {
	ctx, stop := context.WithTimeout(context.Background(), 8*time.Second)
	defer stop()
	r, w := io.Pipe()
	defer r.Close()
	payload := bytes.Repeat([]byte("vesper."), 50000)
	go func() {
		defer w.Close()
		stream(ctx, w, memReader{bytes.NewReader(payload)}, int64(len(payload)), ".mp4")
	}()
	var reply struct{ URL string }
	if err := json.NewDecoder(r).Decode(&reply); err != nil {
		t.Fatal(err)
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

func TestMacMatroska(t *testing.T) {
	if _, err := os.Stat(ffbin + "ffmpeg"); err != nil {
		t.Skip("requires ffmpeg")
	}
	ctx, stop := context.WithTimeout(context.Background(), 60*time.Second)
	defer stop()
	video, err := exec.CommandContext(ctx, ffbin+"ffmpeg", "-v", "error", "-f", "lavfi", "-i", "testsrc2=size=480x270:rate=24", "-f", "lavfi", "-i", "sine=frequency=220", "-f", "lavfi", "-i", "sine=frequency=880", "-map", "0:v", "-map", "1:a", "-map", "2:a", "-metadata:s:a:0", "language=eng", "-metadata:s:a:1", "language=rus", "-t", "19", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-f", "matroska", "pipe:1").Output()
	if err != nil {
		t.Fatal(err)
	}
	// Matroska written to a pipe has no duration. Remux the test sample with an index.
	path := t.TempDir() + "/sample.mkv"
	cmd := exec.CommandContext(ctx, ffbin+"ffmpeg", "-v", "error", "-i", "pipe:0", "-map", "0", "-c", "copy", path)
	cmd.Stdin = bytes.NewReader(video)
	if err = cmd.Run(); err != nil {
		t.Fatal(err)
	}
	video, err = os.ReadFile(path)
	if err != nil {
		t.Fatal(err)
	}
	r, w := io.Pipe()
	defer r.Close()
	go func() { defer w.Close(); stream(ctx, w, memReader{bytes.NewReader(video)}, int64(len(video)), ".mkv") }()
	var reply struct{ URL string }
	if err = json.NewDecoder(r).Decode(&reply); err != nil {
		t.Fatal(err)
	}
	for _, name := range []string{"index.m3u8", "8.ts", "0.ts", "tracks.json", "audio-1/8.ts", "audio-2/8.ts"} {
		req, _ := http.NewRequestWithContext(ctx, "GET", strings.TrimSuffix(reply.URL, "index.m3u8")+name, nil)
		res, err := http.DefaultClient.Do(req)
		if err != nil {
			t.Fatal(err)
		}
		data, err := io.ReadAll(res.Body)
		res.Body.Close()
		if err != nil || res.StatusCode != 200 || len(data) < 100 {
			t.Fatal(name, len(data), res.StatusCode, err)
		}
		if name == "tracks.json" {
			var tracks []audioTrack
			if json.Unmarshal(data, &tracks) != nil || len(tracks) != 2 || !tracks[1].Active || tracks[0].Active {
				t.Fatal(string(data))
			}
			continue
		}
		if strings.HasPrefix(name, "audio-") {
			decode := exec.Command(ffbin+"ffmpeg", "-v", "error", "-i", "pipe:0", "-ar", "8000", "-ac", "1", "-f", "s16le", "pipe:1")
			decode.Stdin = bytes.NewReader(data)
			pcm, e := decode.Output()
			if e != nil || len(pcm) < 16000 {
				t.Fatal("missing audio")
			}
			changes := 0
			for i := 3; i < 16000; i += 2 {
				if pcm[i-2] < 128 && pcm[i] >= 128 {
					changes++
				}
			}
			want := 220
			if name == "audio-2/8.ts" {
				want = 880
			}
			if changes < want-60 || changes > want+60 {
				t.Fatal(name, changes)
			}
		}
		if name == "index.m3u8" && !bytes.Contains(data, []byte("16.ts")) {
			t.Fatal("missing last segment")
		}
		if name != "index.m3u8" && (data[0] != 0x47 || len(data)%188 != 0) {
			t.Fatal("not MPEG-TS")
		}
	}
}
