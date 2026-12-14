package main

import (
	"context"
	"errors"
	"io"
	"os"
	"sync"

	"github.com/anacrolix/torrent/metainfo"
	"github.com/anacrolix/torrent/storage"
)

const cacheLimit = 96 << 20

var errStorage = errors.New("storage")

// Each active film gets an unlinked scratch file. No path from a torrent reaches
// the filesystem. Only the most recently used whole pieces occupy slots.
type scratch struct {
	directory string
	limit     int64
}
type slots struct {
	sync.Mutex
	file    *os.File
	path    string
	stride  int64
	count   int
	tick    uint64
	byIndex map[int]*slot
}
type slot struct {
	offset   int64
	used     uint64
	complete bool
}
type cachedPiece struct {
	s     *slots
	index int
	size  int64
}

func (c scratch) OpenTorrent(_ context.Context, info *metainfo.Info, _ metainfo.Hash) (storage.TorrentImpl, error) {
	var zero storage.TorrentImpl
	n := info.PieceLength
	if n < 16384 || n > c.limit/3 || info.NumPieces() > 300000 || len(info.Files) > 12000 {
		return zero, errStorage
	}
	f, err := os.CreateTemp(c.directory, "vesper-buffer-*")
	if err != nil {
		return zero, errStorage
	}
	path := f.Name()
	if os.Remove(path) == nil {
		path = ""
	}
	count := int(c.limit / n)
	s := &slots{file: f, path: path, stride: n, count: count, byIndex: make(map[int]*slot)}
	return storage.TorrentImpl{
		Piece: func(p metainfo.Piece) storage.PieceImpl { return cachedPiece{s, p.Index(), p.Length()} },
		Close: func() error {
			err := f.Close()
			if path != "" {
				os.Remove(path)
			}
			return err
		},
	}, nil
}

func (p cachedPiece) WriteAt(b []byte, off int64) (int, error) {
	s := p.s
	s.Lock()
	defer s.Unlock()
	if off < 0 || off > p.size || int64(len(b)) > p.size-off {
		return 0, errStorage
	}
	item := s.byIndex[p.index]
	if item == nil {
		base := int64(len(s.byIndex)) * s.stride
		if len(s.byIndex) == s.count {
			victim := -1
			var oldest *slot
			for i, v := range s.byIndex {
				if oldest == nil || v.used < oldest.used {
					victim = i
					oldest = v
				}
			}
			base = oldest.offset
			delete(s.byIndex, victim)
		}
		item = &slot{offset: base}
		s.byIndex[p.index] = item
	}
	s.tick++
	item.used = s.tick
	item.complete = false
	return s.file.WriteAt(b, item.offset+off)
}

func (p cachedPiece) ReadAt(b []byte, off int64) (int, error) {
	s := p.s
	s.Lock()
	defer s.Unlock()
	item := s.byIndex[p.index]
	if item == nil || off < 0 || off >= p.size {
		return 0, io.EOF
	}
	s.tick++
	item.used = s.tick
	n, err := s.file.ReadAt(b[:min(int64(len(b)), p.size-off)], item.offset+off)
	if n < len(b) && err == nil {
		err = io.EOF
	}
	return n, err
}

func (p cachedPiece) MarkComplete() error {
	p.s.Lock()
	defer p.s.Unlock()
	if item := p.s.byIndex[p.index]; item != nil {
		item.complete = true
		return nil
	}
	return errStorage
}
func (p cachedPiece) MarkNotComplete() error {
	p.s.Lock()
	defer p.s.Unlock()
	if item := p.s.byIndex[p.index]; item != nil {
		item.complete = false
	}
	return nil
}
func (p cachedPiece) Completion() storage.Completion {
	p.s.Lock()
	defer p.s.Unlock()
	item := p.s.byIndex[p.index]
	return storage.Completion{Ok: true, Complete: item != nil && item.complete}
}
