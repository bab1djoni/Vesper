package catalog

import (
	"context"
	"fmt"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"reflect"
	"testing"
	"time"
)

func TestRegistryAllowedHostsOnly(t *testing.T) {
	m := mirrors["RuTor"]
	data := "id: rutor\nlinks:\n  - https://rutor.is/\n  - https://rutor.is/\n  - https://rutor.info.evil.test/\n  - https://rutor.info@evil.test/\n  - http://rutor.info/\n  - https://rutor.info/search\nlegacylinks:\n  - https://rutor.info/"
	if !reflect.DeepEqual(m.links(data), []string{"https://rutor.is"}) {
		t.Fatal("unreviewed origin")
	}
	if got := m.links("id: other\nlinks:\n  - https://rutor.is/"); len(got) != 0 {
		t.Fatal("wrong registry")
	}
	if os.Getenv("VESPER_CHECK_REGISTRY") == "1" && !reflect.DeepEqual(m.refresh(t.Context()), m.allowed) {
		t.Error("live registry unavailable or changed")
	}
}

func TestRememberVerifiedMirror(t *testing.T) {
	path := filepath.Join(t.TempDir(), "state.json")
	attempts := 0
	primary := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) { attempts++; fmt.Fprint(w, "unexpected page") }))
	defer primary.Close()
	fallback := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) { fmt.Fprint(w, "ничего не найдено") }))
	defer fallback.Close()
	m := mirrorPolicy{"mock", []string{primary.URL, fallback.URL}}
	mirrorState{Active: []string{"https://untrusted.invalid"}, Refresh: time.Now().Add(time.Hour)}.save(path)
	s := site{"RuTor", primary.URL}
	for range 2 {
		winner, rows, err := s.withMirrors(t.Context(), movie, time.Second, m, path)
		if err != nil || len(rows) != 0 || winner.origin != fallback.URL {
			t.Fatal("did not use valid mirror", err)
		}
	}
	if attempts != 1 {
		t.Fatal("repeated failed request")
	}
	if got := m.load(path, time.Now().Add(7*time.Hour)); got.Active[0] != primary.URL {
		t.Fatal("preference did not expire")
	}
}

func TestMirrorSkipsEmptyAndCancelled(t *testing.T) {
	calls := 0
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		calls++
		fmt.Fprint(w, "ничего не найдено")
	}))
	defer server.Close()
	path := filepath.Join(t.TempDir(), "state.json")
	mirrorState{Refresh: time.Now().Add(time.Hour)}.save(path)
	m := mirrorPolicy{"mock", []string{server.URL, server.URL + "/other"}}
	s := site{"RuTor", server.URL}
	if _, _, err := s.withMirrors(t.Context(), movie, time.Second, m, path); err != nil || calls != 1 {
		t.Fatal("empty result retried")
	}
	ctx, cancel := context.WithCancel(t.Context())
	cancel()
	if _, _, err := s.withMirrors(ctx, movie, time.Second, m, path); err == nil || calls != 1 {
		t.Fatal("cancelled search made a request")
	}
}
