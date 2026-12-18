package main

import (
	"context"
	"encoding/binary"
	"fmt"
	"io"
	"time"
)

const readTimeout = 12 * time.Second

type segment struct {
	offset int64
	length int
}

const block = 128 << 10

func commands(ctx context.Context, lines <-chan string, cancel context.CancelFunc) <-chan segment {
	ch := make(chan segment)
	go func() {
		defer close(ch)
		defer cancel()
		for text := range lines {
			var next segment
			if n, err := fmt.Sscan(text, &next.offset, &next.length); err != nil || n != 2 || next.offset < 0 || next.length <= 0 || next.length > block {
				return
			}
			select {
			case <-ctx.Done():
				return
			case ch <- next:
			}
		}
	}()
	return ch
}

func serve(ctx context.Context, cmd <-chan segment, out io.Writer, r fileReader, size int64) {
	buf := make([]byte, 4+block)
	var at int64
	for req := range cmd {
		n := 0
		var err error
		if req.offset > size {
			err = io.ErrUnexpectedEOF
		} else if req.offset < size {
			if req.offset != at {
				at, err = r.Seek(req.offset, io.SeekStart)
			}
			if err == nil {
				read, stop := context.WithTimeout(ctx, readTimeout)
				r.SetContext(read)
				n, err = r.Read(buf[4 : 4+min(int64(req.length), size-at)])
				stop()
				at += int64(n)
				if n > 0 {
					err = nil
				}
			}
		}
		if ctx.Err() != nil {
			return
		}
		count := uint32(n)
		if err != nil {
			count = ^uint32(0)
		}
		binary.BigEndian.PutUint32(buf, count)
		if _, e := out.Write(buf[:4+n]); e != nil {
			return
		}
	}
}
