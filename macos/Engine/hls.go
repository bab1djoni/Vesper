package main

import (
	"context"
	"encoding/json"
	"fmt"
	"math"
	"net/http"
	"os"
	"os/exec"
	"strconv"
	"strings"
	"time"
)

// AVKit cannot demux Matroska. Generate only requested segments, without
// writing the video to disk. Use the existing Homebrew binaries if present.
const ffbin = "/opt/homebrew/bin/"
const segmentDuration = 8

type audioTrack struct {
	Index    int    `json:"id"`
	Language string `json:"language"`
	Title    string `json:"title"`
	Active   bool   `json:"active"`
}

type converter struct {
	tracks  []audioTrack
	source  string
	format  string
	lock    chan struct{}
	seconds float64
	audio   string
}

func newConverter(source, ext string) *converter {
	format := map[string]string{".mkv": "matroska", ".webm": "matroska", ".avi": "avi", ".ts": "mpegts", ".m2ts": "mpegts"}[ext]
	if format == "" {
		return nil
	}
	for _, name := range []string{"ffmpeg", "ffprobe"} {
		if _, err := os.Stat(ffbin + name); err != nil {
			return nil
		}
	}
	return &converter{source: source, format: format, lock: make(chan struct{}, 1)}
}

func (c *converter) probe(ctx context.Context) bool {
	if c.seconds > 0 {
		return true
	}
	data, err := exec.CommandContext(ctx, ffbin+"ffprobe", "-v", "error", "-protocol_whitelist", "http,tcp", "-f", c.format,
		"-select_streams", "a", "-show_entries", "format=duration:stream=index:stream_tags=language,title", "-of", "json", c.source).Output()
	if err != nil {
		return false
	}
	var meta struct {
		Format  struct{ Duration string }
		Streams []struct {
			Index int
			Tags  struct{ Language, Title string }
		}
	}
	if json.Unmarshal(data, &meta) != nil {
		return false
	}
	d, err := strconv.ParseFloat(meta.Format.Duration, 64)
	if err != nil || math.IsNaN(d) || d <= 0 || d > 86400 {
		return false
	}
	c.seconds = d
	c.audio = "0:a:0?"
	for _, track := range meta.Streams {
		if track.Tags.Language == "rus" || track.Tags.Language == "ru" {
			c.audio = fmt.Sprintf("0:%d", track.Index)
			break
		}
	}
	for i, track := range meta.Streams {
		active := c.audio == fmt.Sprintf("0:%d", track.Index) || (i == 0 && c.audio == "0:a:0?")
		c.tracks = append(c.tracks, audioTrack{track.Index, track.Tags.Language, track.Tags.Title, active})
	}
	return true
}

func (c *converter) serve(w http.ResponseWriter, r *http.Request, name string) {
	ctx, cancel := context.WithTimeout(r.Context(), 60*time.Second)
	defer cancel()
	select {
	case c.lock <- struct{}{}:
		defer func() { <-c.lock }()
	case <-ctx.Done():
		return
	}
	if !c.probe(ctx) {
		http.Error(w, "media", 502)
		return
	}
	if name == "tracks.json" {
		w.Header().Set("Content-Type", "application/json")
		json.NewEncoder(w).Encode(c.tracks)
		return
	}
	audio := c.audio
	if prefix, rest, ok := strings.Cut(name, "/"); ok {
		found := false
		for _, track := range c.tracks {
			if prefix == fmt.Sprintf("audio-%d", track.Index) {
				audio = fmt.Sprintf("0:%d", track.Index)
				found = true
				break
			}
		}
		if !found {
			http.NotFound(w, r)
			return
		}
		name = rest
	}
	if name == "index.m3u8" {
		w.Header().Set("Content-Type", "application/vnd.apple.mpegurl")
		fmt.Fprintf(w, "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXT-X-TARGETDURATION:%d\n", segmentDuration)
		for i := 0; float64(i) < c.seconds; i += segmentDuration {
			fmt.Fprintf(w, "#EXTINF:%.4f,\n%d.ts\n", min(float64(segmentDuration), c.seconds-float64(i)), i)
		}
		fmt.Fprintln(w, "#EXT-X-ENDLIST")
		return
	}
	at, err := strconv.Atoi(strings.TrimSuffix(name, ".ts"))
	if err != nil || at < 0 || at%segmentDuration != 0 || float64(at) >= c.seconds || !strings.HasSuffix(name, ".ts") {
		http.NotFound(w, r)
		return
	}
	w.Header().Set("Content-Type", "video/mp2t")
	if r.Method == "HEAD" {
		return
	}
	cmd := exec.CommandContext(ctx, ffbin+"ffmpeg", "-nostdin", "-v", "error", "-protocol_whitelist", "http,tcp", "-ss", strconv.Itoa(at), "-threads", "2", "-f", c.format, "-i", c.source,
		"-t", strconv.Itoa(segmentDuration), "-map", "0:v:0", "-map", audio, "-vf", "scale=w='min(iw,1920)':h='min(ih,1080)':force_original_aspect_ratio=decrease:force_divisible_by=2,format=nv12",
		"-c:v", "h264_videotoolbox", "-b:v", "5M", "-realtime", "1", "-c:a", "aac", "-ac", "2", "-ar", "48000", "-output_ts_offset", strconv.Itoa(at), "-muxdelay", "0", "-f", "mpegts", "pipe:1")
	cmd.Stdout = w
	if err := cmd.Run(); err != nil {
		panic(http.ErrAbortHandler)
	}
}
