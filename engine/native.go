package main

/*
#cgo LDFLAGS: -lvesper_torrent
#cgo windows LDFLAGS: -static -lkernel32 -lntdll -luserenv -lws2_32 -ldbghelp -lsynchronization
#cgo android LDFLAGS: -ldl -llog -lm
#include <stdint.h>
#include <stdbool.h>
#include <stddef.h>

typedef struct Session Session;
Session *vesper_open(const uint8_t *hash);
const uint8_t *vesper_metadata(Session *, size_t *length);
bool vesper_configure(Session *, uint64_t size, size_t stride, const uint8_t *hashes, size_t n);
int32_t vesper_read(Session *, uint64_t offset, uint64_t end, uint8_t *out, size_t n);
void vesper_close(Session *);
*/
import "C"

import (
	"context"
	"encoding/hex"
	"errors"
	"io"
	"strings"
	"unsafe"

	"github.com/anacrolix/torrent/metainfo"
)

type session struct{ handle *C.Session }

func openTorrent(key string) (*session, error) {
	hash, err := hex.DecodeString(key)
	if err != nil || len(hash) != 20 {
		return nil, errors.New("unavailable")
	}
	handle := C.vesper_open((*C.uint8_t)(unsafe.Pointer(&hash[0])))
	if handle == nil {
		return nil, errors.New("generic")
	}
	return &session{handle}, nil
}

func (s *session) Close() {
	C.vesper_close(s.handle)
	s.handle = nil
}

func (s *session) source(ctx context.Context) (fileSource, error) {
	var length C.size_t
	for ctx.Err() == nil {
		raw := C.vesper_metadata(s.handle, &length)
		if raw == nil {
			continue
		}
		mi := metainfo.MetaInfo{InfoBytes: unsafe.Slice((*byte)(unsafe.Pointer(raw)), int(length))}
		info, err := mi.UnmarshalInfo()
		if err != nil {
			break
		}
		return s.files(info)
	}
	return fileSource{}, errors.New("metadata")
}

func (s *session) files(info metainfo.Info) (fileSource, error) {
	invalid := errors.New("metadata")
	if info.PieceLength < 16384 || info.PieceLength > 32<<20 || len(info.Pieces) == 0 || len(info.Pieces) > 300000*20 || len(info.Files) > 12000 {
		return fileSource{}, invalid
	}
	var names []string
	var sizes, starts []int64
	var total int64
	if len(info.Files) == 0 {
		names = []string{info.BestName()}
		sizes = []int64{info.Length}
	} else {
		if info.Length != 0 {
			return fileSource{}, invalid
		}
		root := info.BestName()
		if len(root) > 4096 {
			return fileSource{}, invalid
		}
		if root != "" && root != metainfo.NoName {
			root += "/"
		} else {
			root = ""
		}
		nameBytes := 0
		for _, file := range info.Files {
			path := strings.Join(file.BestPath(), "/")
			nameBytes += len(root) + len(path)
			if nameBytes > 8<<20 {
				return fileSource{}, invalid
			}
			names = append(names, root+path)
			sizes = append(sizes, file.Length)
		}
	}
	for _, size := range sizes {
		if size < 0 || size > 300000*info.PieceLength-total {
			return fileSource{}, invalid
		}
		starts = append(starts, total)
		total += size
	}
	if !C.vesper_configure(s.handle, C.uint64_t(total), C.size_t(info.PieceLength), (*C.uint8_t)(unsafe.Pointer(&info.Pieces[0])), C.size_t(len(info.Pieces))) {
		return fileSource{}, invalid
	}
	return fileSource{names: names, sizes: sizes, open: func(i int) (fileReader, int64, error) {
		if i < 0 || i >= len(sizes) || sizes[i] <= 0 {
			return nil, 0, errors.New("episode")
		}
		return &reader{s: s, start: starts[i], size: sizes[i], ctx: context.Background()}, sizes[i], nil
	}}, nil
}

type reader struct {
	s               *session
	start, size, at int64
	ctx             context.Context
}

func (r *reader) Close() error                   { return nil }
func (r *reader) SetContext(ctx context.Context) { r.ctx = ctx }
func (r *reader) Seek(offset int64, whence int) (int64, error) {
	switch whence {
	case io.SeekStart:
	case io.SeekCurrent:
		offset += r.at
	case io.SeekEnd:
		offset += r.size
	default:
		return r.at, errors.New("seek")
	}
	if offset < 0 || offset > r.size {
		return r.at, errors.New("seek")
	}
	r.at = offset
	return offset, nil
}
func (r *reader) Read(out []byte) (int, error) {
	if len(out) == 0 {
		return 0, nil
	}
	if r.at == r.size {
		return 0, io.EOF
	}
	for r.ctx.Err() == nil {
		n := int(C.vesper_read(r.s.handle, C.uint64_t(r.start+r.at), C.uint64_t(r.start+r.size), (*C.uint8_t)(unsafe.Pointer(&out[0])), C.size_t(min(block, len(out)))))
		if n < 0 {
			return 0, errors.New("storage")
		}
		if n > 0 {
			r.at += int64(n)
			return n, nil
		}
	}
	return 0, r.ctx.Err()
}
