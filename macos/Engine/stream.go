package main

import (
	"context"
	"crypto/rand"
	"encoding/hex"
	"encoding/json"
	"io"
	"net"
	"net/http"
	"strings"
	"sync"
	"time"
)

// Each range gets its own cursor. Only one call may enter the Rust session.
type sessionReader struct {
	mu  *sync.Mutex
	r   fileReader
	ctx context.Context
}

func (s sessionReader) ReadAt(buf []byte, at int64) (int, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	ctx, cancel := context.WithTimeout(s.ctx, 30*time.Second)
	defer cancel()
	if err := ctx.Err(); err != nil {
		return 0, err
	}
	s.r.SetContext(ctx)
	if _, err := s.r.Seek(at, io.SeekStart); err != nil {
		return 0, err
	}
	return io.ReadFull(s.r, buf)
}

func stream(ctx context.Context, out io.Writer, reader fileReader, size int64, ext string) {
	var mu sync.Mutex
	serveMovie(ctx, out, ext, func(w http.ResponseWriter, r *http.Request) {
		src := io.NewSectionReader(sessionReader{&mu, reader, r.Context()}, 0, size)
		http.ServeContent(w, r, "video"+ext, time.Time{}, src)
	})
	// Drain any active native read before the caller frees the session.
	mu.Lock()
	mu.Unlock()
}

func serveMovie(ctx context.Context, out io.Writer, ext string, video http.HandlerFunc) {
	l, err := net.Listen("tcp4", "127.0.0.1:0")
	if err != nil {
		json.NewEncoder(out).Encode(map[string]string{"error": "local"})
		return
	}
	defer l.Close()
	var key [24]byte
	rand.Read(key[:])
	path := "/" + hex.EncodeToString(key[:]) + ext
	host := l.Addr().String()
	url := "http://" + host + path
	convert := newConverter(url, ext)
	if convert != nil {
		url += "/index.m3u8"
	}
	srv := http.Server{ReadHeaderTimeout: 5 * time.Second, IdleTimeout: 20 * time.Second,
		BaseContext: func(net.Listener) context.Context { return ctx },
		Handler: http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
			if r.Host != host || (r.Method != "GET" && r.Method != "HEAD") {
				http.NotFound(w, r)
				return
			}
			w.Header().Set("Cache-Control", "no-store")
			if convert != nil && strings.HasPrefix(r.URL.Path, path+"/") {
				convert.serve(w, r, strings.TrimPrefix(r.URL.Path, path+"/"))
				return
			}
			if r.URL.Path != path {
				http.NotFound(w, r)
				return
			}
			video(w, r)
		})}
	if json.NewEncoder(out).Encode(map[string]string{"url": url}) != nil {
		return
	}
	done := make(chan struct{})
	go func() { srv.Serve(l); close(done) }()
	select {
	case <-ctx.Done():
	case <-done:
	}
	srv.Close()
}
