package main

import (
	"bufio"
	"context"
	"encoding/json"
	"io"
	"path"
	"strings"
	"time"
	"unicode"
	"unicode/utf8"

	"vesper/catalog"
)

type fileReader interface {
	io.ReadSeekCloser
	SetContext(context.Context)
}

type fileSource struct {
	names []string
	sizes []int64
	open  func(index int) (fileReader, int64, error)
}

type offeredFile struct {
	Index int    `json:"index"`
	Name  string `json:"name"`
	Size  int64  `json:"size"`
}

type episodeChoice struct {
	Error string        `json:"error"`
	Files []offeredFile `json:"files"`
}

type readyReply struct {
	Length    int64  `json:"length"`
	Extension string `json:"extension,omitempty"`
}

var videoExtensions = map[string]bool{
	".mkv":  true,
	".mp4":  true,
	".avi":  true,
	".m4v":  true,
	".webm": true,
	".mov":  true,
	".ts":   true,
	".m2ts": true,
	".mpg":  true,
	".mpeg": true,
}

func videoExtension(name string) string {
	base := strings.ReplaceAll(name, "\\", "/")
	if slash := strings.LastIndexByte(base, '/'); slash >= 0 {
		base = base[slash+1:]
	}
	ext := strings.ToLower(path.Ext(base))
	if videoExtensions[ext] {
		return ext
	}
	return ""
}

func inputLines(ctx context.Context, scanner *bufio.Scanner, cancel context.CancelFunc) <-chan string {
	lines := make(chan string)
	go func() {
		defer close(lines)
		defer cancel()
		for scanner.Scan() {
			select {
			case lines <- scanner.Text():
			case <-ctx.Done():
				return
			}
		}
	}()
	return lines
}

func safeRelativeName(raw string) (string, bool) {
	if raw == "" || !utf8.ValidString(raw) {
		return "", false
	}
	name := strings.ReplaceAll(raw, "\\", "/")
	if strings.HasPrefix(name, "/") {
		return "", false
	}
	if len(name) >= 2 && name[1] == ':' &&
		(name[0] >= 'a' && name[0] <= 'z' || name[0] >= 'A' && name[0] <= 'Z') {
		return "", false
	}
	if utf8.RuneCountInString(name) > maxChoiceName {
		return "", false
	}
	for _, r := range name {
		if unicode.IsControl(r) {
			return "", false
		}
	}
	for _, part := range strings.Split(name, "/") {
		if part == ".." {
			return "", false
		}
	}
	clean := path.Clean(name)
	if clean == "." || clean == ".." || strings.HasPrefix(clean, "../") {
		return "", false
	}
	return name, true
}

func offeredFiles(paths []string, sizes []int64, candidates []int) []offeredFile {
	if len(candidates) == 0 {
		return nil
	}
	seen := make(map[int]bool, len(candidates))
	files := make([]offeredFile, 0, min(len(candidates), maxChoiceFiles))
	for _, index := range candidates {
		if index < 0 || index >= len(paths) || index >= len(sizes) || sizes[index] <= 0 || seen[index] {
			continue
		}
		name, ok := safeRelativeName(paths[index])
		if !ok {
			continue
		}
		seen[index] = true
		files = append(files, offeredFile{Index: index, Name: name, Size: sizes[index]})
		if len(files) > maxChoiceFiles {
			return nil
		}
	}
	if len(files) == 0 {
		return nil
	}
	return files
}

func episodePayload(files []offeredFile) ([]byte, bool) {
	if len(files) == 0 || len(files) > maxChoiceFiles {
		return nil, false
	}
	data, err := json.Marshal(episodeChoice{Error: "episode", Files: files})
	if err != nil || len(data) >= maxChoiceReply {
		return nil, false
	}
	return data, true
}

func parseFileChoice(line string, allowed map[int]bool) (int, bool) {
	decoder := json.NewDecoder(strings.NewReader(line))
	token, err := decoder.Token()
	if err != nil {
		return 0, false
	}
	if delim, ok := token.(json.Delim); !ok || delim != '{' {
		return 0, false
	}
	seen := false
	index := 0
	for decoder.More() {
		keyToken, err := decoder.Token()
		if err != nil {
			return 0, false
		}
		key, ok := keyToken.(string)
		if !ok || key != "fileIndex" || seen {
			return 0, false
		}
		seen = true
		var value *int
		if err := decoder.Decode(&value); err != nil || value == nil {
			return 0, false
		}
		index = *value
	}
	end, err := decoder.Token()
	if err != nil {
		return 0, false
	}
	if delim, ok := end.(json.Delim); !ok || delim != '}' {
		return 0, false
	}
	if !seen || !allowed[index] {
		return 0, false
	}
	var extra any
	if err := decoder.Decode(&extra); err != io.EOF {
		return 0, false
	}
	return index, true
}

func waitFileChoice(ctx context.Context, lines <-chan string, files []offeredFile, timeout time.Duration) (int, bool) {
	allowed := make(map[int]bool, len(files))
	for _, file := range files {
		allowed[file.Index] = true
	}
	wait, stop := context.WithTimeout(ctx, timeout)
	defer stop()
	select {
	case <-ctx.Done():
		return 0, false
	case <-wait.Done():
		return 0, false
	case line, ok := <-lines:
		if !ok {
			return 0, false
		}
		return parseFileChoice(line, allowed)
	}
}

func playSession(ctx context.Context, cancel context.CancelFunc, in request, row catalog.Result, out io.Writer, lines <-chan string, src fileSource, choiceTimeout time.Duration) {
	playSessionWithCandidates(ctx, cancel, in, row, out, lines, src, choiceTimeout, catalog.VideoCandidates)
}

func playSessionWithCandidates(ctx context.Context, cancel context.CancelFunc, in request, row catalog.Result, out io.Writer, lines <-chan string, src fileSource, choiceTimeout time.Duration, candidates func([]string, []int64, catalog.Query, catalog.Result) []int) {
	reply := json.NewEncoder(out)
	fail := func(code string) { _ = reply.Encode(map[string]string{"error": code}) }
	index, err := catalog.Select(src.names, src.sizes, in.Query, row)
	if err != nil && in.AllowFileChoice && (in.Query.Season > 0 || in.Query.Anime) {
		offered := offeredFiles(src.names, src.sizes, candidates(src.names, src.sizes, in.Query, row))
		if payload, ok := episodePayload(offered); ok {
			if _, writeErr := out.Write(append(payload, '\n')); writeErr != nil {
				return
			}
			chosen, ok := waitFileChoice(ctx, lines, offered, choiceTimeout)
			if !ok {
				if ctx.Err() != nil {
					return
				}
				fail("episode")
				return
			}
			index = chosen
			err = nil
		}
	}
	if err != nil || index < 0 || index >= len(src.names) || index >= len(src.sizes) || src.sizes[index] <= 0 || src.open == nil {
		fail("episode")
		return
	}
	reader, length, err := src.open(index)
	if err != nil || length <= 0 {
		fail("episode")
		return
	}
	defer reader.Close()
	if in.Stream {
		stream(ctx, out, reader, length, videoExtension(src.names[index]))
		return
	}
	ready := readyReply{Length: length}
	if in.AllowFileChoice {
		ready.Extension = videoExtension(src.names[index])
	}
	if reply.Encode(ready) != nil {
		return
	}
	reads := commands(ctx, lines, cancel)
	serve(ctx, reads, out, reader, length)
}
