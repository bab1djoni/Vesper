package main

import (
	"bufio"
	"context"
	"encoding/binary"
	"encoding/hex"
	"errors"
	"fmt"
	"io"
	"log/slog"
	"net"
	"time"

	"github.com/anacrolix/torrent"
	"github.com/anacrolix/torrent/iplist"
	"github.com/anacrolix/torrent/metainfo"
	"vesper/catalog"
)

// Only public peers discovered through the DHT or peer exchange. No incoming
// peers, advertised tracker URLs, web seeds, local discovery or port mapping.
type reserved struct{}

func (reserved) NumRanges() int { return 1 }
func (reserved) Lookup(ip net.IP) (iplist.Range, bool) {
	v := ip.To4()
	deny := v == nil || !ip.IsGlobalUnicast() || ip.IsPrivate() || v[0] == 0 || v[0] >= 224 ||
		v[0] == 100 && v[1] >= 64 && v[1] <= 127 || v[0] == 198 && (v[1] == 18 || v[1] == 19)
	return iplist.Range{First: ip, Last: ip, Description: "nonpublic"}, deny
}

func settings(dir string) *torrent.ClientConfig {
	c := torrent.NewDefaultClientConfig()
	c.DefaultStorage = scratch{dir, cacheLimit}
	c.ListenPort = 0
	c.NoDefaultPortForwarding = true
	c.DisableIPv6 = true
	c.NoUpload = true
	c.Seed = false
	c.AcceptPeerConnections = false
	c.DisableTrackers = true
	c.DisableWebtorrent = true
	c.DisableWebseeds = true
	c.IPBlocklist = reserved{}
	c.EstablishedConnsPerTorrent = 28
	c.HalfOpenConnsPerTorrent = 10
	c.TotalHalfOpenConns = 10
	c.TorrentPeersHighWater = 160
	c.MaxUnverifiedBytes = 32 << 20
	c.PieceHashersPerTorrent = 1
	c.Slogger = slog.New(slog.NewTextHandler(io.Discard, nil))
	return c
}

func openMovie(ctx context.Context, c *torrent.Client, q catalog.Query, row catalog.Result) (torrent.Reader, int64, error) {
	var hash metainfo.Hash
	if n, err := hex.Decode(hash[:], []byte(row.Hash)); err != nil || n != len(hash) {
		return nil, 0, errors.New("unavailable")
	}
	film, _ := c.AddTorrentInfoHash(hash)
	select {
	case <-ctx.Done():
		return nil, 0, errors.New("metadata")
	case <-film.GotInfo():
	}
	files := film.Files()
	names := make([]string, len(files))
	sizes := make([]int64, len(files))
	for i, f := range files {
		names[i] = f.Path()
		sizes[i] = f.Length()
	}
	idx, err := catalog.Select(names, sizes, q, row)
	if err != nil || idx < 0 || idx >= len(files) || sizes[idx] <= 0 {
		return nil, 0, errors.New("episode")
	}
	r := files[idx].NewReader()
	r.SetReadahead(12 << 20)
	return r, sizes[idx], nil
}

type segment struct {
	offset int64
	length int
}

const block = 128 << 10

func commands(ctx context.Context, in *bufio.Scanner, cancel context.CancelFunc) <-chan segment {
	ch := make(chan segment)
	go func() {
		defer close(ch)
		defer cancel()
		for in.Scan() {
			var next segment
			if n, err := fmt.Sscan(in.Text(), &next.offset, &next.length); err != nil || n != 2 || next.offset < 0 || next.length <= 0 || next.length > block {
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

func serve(ctx context.Context, cmd <-chan segment, out io.Writer, r torrent.Reader, size int64) {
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
				read, stop := context.WithTimeout(ctx, 12*time.Second)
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
