package main

import (
	"bytes"
	"context"
	"encoding/json"
	"testing"
	"vesper/catalog"
)

func TestEngineNeverStartsOnHealth(t *testing.T) {
	var out bytes.Buffer
	run(bytes.NewBufferString("{\"op\":\"health\"}\n"), &out)
	if out.String() != "{\"ok\":true}\n" {
		t.Fatal(out.String())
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
