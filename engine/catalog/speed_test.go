package catalog

import (
	"context"
	"testing"
	"time"
)

func TestFastPrimarySearch(t *testing.T) {
	ready := func(ctx context.Context) ([]Result, error) {
		return []Result{{Hash: "a", Seeds: 2, Audio: "Русская озвучка"}, {Hash: "b", Seeds: 1, Audio: "Русская озвучка"}, {Hash: "c", Seeds: 8, Audio: "Русская озвучка"}}, nil
	}
	wait := func(d time.Duration, row Result) lookup {
		return func(ctx context.Context) ([]Result, error) {
			select {
			case <-ctx.Done():
				return nil, ctx.Err()
			case <-time.After(d):
				return []Result{row}, nil
			}
		}
	}
	stopped := make(chan struct{})
	slow := func(ctx context.Context) ([]Result, error) { defer close(stopped); <-ctx.Done(); return nil, ctx.Err() }
	extra := Result{Hash: "d", Audio: "Русская озвучка", Seeds: 4}
	t.Run("waits for AniLiberty after grace and cancels optional work", func(t *testing.T) {
		sources := []lookup{ready, wait(70*time.Millisecond, extra), slow}
		start := time.Now()
		rows, status, err := collectSources(t.Context(), movie, sources, 2*time.Second, 2, 30*time.Millisecond)
		if err != nil || len(rows) != 4 || status != (Report{2, 3}) || time.Since(start) > time.Second {
			t.Fatalf("rows %d, status %v, error %v", len(rows), status, err)
		}
		select {
		case <-stopped:
		case <-time.After(time.Second):
			t.Fatal("optional work was not cancelled")
		}
	})
	t.Run("keeps fast site results during grace", func(t *testing.T) {
		sources := []lookup{ready, wait(5*time.Millisecond, extra), slowLookup}
		start := time.Now()
		rows, status, err := collectSources(t.Context(), movie, sources, 2*time.Second, 1, 80*time.Millisecond)
		if err != nil || len(rows) != 4 || status != (Report{2, 3}) || time.Since(start) < 75*time.Millisecond || time.Since(start) > time.Second {
			t.Fatalf("rows %d, status %v, error %v", len(rows), status, err)
		}
	})
	t.Run("sparse index keeps previous coverage", func(t *testing.T) {
		sparse := func(ctx context.Context) ([]Result, error) {
			rows, _ := ready(ctx)
			rows[2].Seeds = 0
			rows = append(rows, Result{Hash: "e", Seeds: 100, noRussianAudio: true})
			return rows, nil
		}
		rows, status, err := collectSources(t.Context(), movie, []lookup{sparse, wait(60*time.Millisecond, extra)}, time.Second, 1, 5*time.Millisecond)
		if err != nil || len(rows) != 4 || status != (Report{2, 2}) {
			t.Fatalf("rows %d, status %v, error %v", len(rows), status, err)
		}
	})
	t.Run("cancellation returns context error", func(t *testing.T) {
		ctx, cancel := context.WithCancel(t.Context())
		cancel()
		_, _, err := collectSources(ctx, movie, []lookup{ready, slowLookup}, time.Second, 1, 500*time.Millisecond)
		if err != context.Canceled {
			t.Fatal("cancel ignored")
		}
	})
}

func slowLookup(ctx context.Context) ([]Result, error) {
	<-ctx.Done()
	return nil, ctx.Err()
}
