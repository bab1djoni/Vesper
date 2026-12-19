package main

import (
	"context"
	"encoding/json"
	"io"
	"net/http"
	"net/url"
	"regexp"
	"strings"
	"time"
)

// OK serves the media from "/" without an extension. Expose one fixed movie
// as an MP4 to AVKit. The local request can only select a byte range.
var okHost = regexp.MustCompile("^vd[0-9]+[.]okcdn[.]ru$")

func validMovie(u *url.URL) bool {
	if u.Scheme != "https" || u.User != nil || !okHost.MatchString(u.Host) || u.EscapedPath() != "/" || u.Fragment != "" {
		return false
	}
	q := u.Query()
	return q.Get("id") != "" && q.Get("expires") != "" && q.Get("sig") != ""
}

func online(ctx context.Context, out io.Writer, address string) {
	u, err := url.Parse(address)
	if err != nil || !validMovie(u) {
		json.NewEncoder(out).Encode(map[string]string{"error": "url"})
		return
	}
	transport := &http.Transport{ResponseHeaderTimeout: 15 * time.Second, IdleConnTimeout: 15 * time.Second, MaxConnsPerHost: 6}
	defer transport.CloseIdleConnections()
	client := http.Client{Transport: transport, CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }}
	serveMovie(ctx, out, ".mp4", func(w http.ResponseWriter, r *http.Request) {
		req, err := http.NewRequestWithContext(r.Context(), r.Method, address, nil)
		if err != nil {
			http.Error(w, "request", 400)
			return
		}
		if span := r.Header.Get("Range"); span != "" {
			req.Header.Set("Range", span)
		}
		res, err := client.Do(req)
		if err != nil {
			http.Error(w, "media", 502)
			return
		}
		defer res.Body.Close()
		if (res.StatusCode != 200 && res.StatusCode != 206) || !strings.HasPrefix(res.Header.Get("Content-Type"), "video/mp4") {
			http.Error(w, "media", 502)
			return
		}
		for _, name := range []string{"Content-Type", "Content-Range", "Content-Length", "Accept-Ranges"} {
			if value := res.Header.Get(name); value != "" {
				w.Header().Set(name, value)
			}
		}
		w.WriteHeader(res.StatusCode)
		if r.Method == "GET" {
			io.Copy(w, res.Body)
		}
	})
}
