// Word count benchmark — Go implementation. See ../SPEC.md.
// Keep compatible with Go 1.18+ so every selectable Go version can build it. No cgo, no modules.
package main

import (
	"bytes"
	"fmt"
	"os"
	"runtime"
	"sort"
	"strconv"
	"strings"
	"sync"
)

type options struct {
	threads    int
	words      int64
	vocabulary uint32
	seed       uint32
	strategy   string
}

func parseUint(text, name string, min, max uint64) (uint64, error) {
	v, err := strconv.ParseUint(text, 10, 64)
	if err != nil || v < min || v > max {
		return 0, fmt.Errorf("%s must be an integer between %d and %d", name, min, max)
	}
	return v, nil
}

func parseArgs(args []string) (options, error) {
	o := options{threads: 1, words: 5000000, vocabulary: 100000, seed: 42, strategy: "builtin"}
	for i := 0; i < len(args); i++ {
		switch args[i] {
		case "--threads":
			if i+1 >= len(args) {
				return o, fmt.Errorf("--threads needs a value")
			}
			i++
			v, err := parseUint(args[i], "threads", 1, 4096)
			if err != nil {
				return o, err
			}
			o.threads = int(v)
		case "--param":
			if i+1 >= len(args) {
				return o, fmt.Errorf("--param needs key=value")
			}
			i++
			eq := strings.IndexByte(args[i], '=')
			if eq <= 0 {
				return o, fmt.Errorf("--param needs key=value")
			}
			key, value := args[i][:eq], args[i][eq+1:]
			switch key {
			case "words":
				v, err := parseUint(value, "words", 1, 100000000)
				if err != nil {
					return o, err
				}
				o.words = int64(v)
			case "vocabulary":
				v, err := parseUint(value, "vocabulary", 1, 10000000)
				if err != nil {
					return o, err
				}
				o.vocabulary = uint32(v)
			case "seed":
				v, err := parseUint(value, "seed", 1, 4294967295)
				if err != nil {
					return o, err
				}
				o.seed = uint32(v)
			case "strategy":
				switch value {
				case "builtin", "openaddressing":
					o.strategy = value
				default:
					return o, fmt.Errorf("unknown strategy '%s'", value)
				}
			default:
				return o, fmt.Errorf("unknown parameter '%s'", key)
			}
		default:
			return o, fmt.Errorf("unknown argument '%s'", args[i])
		}
	}
	return o, nil
}

// ------------------------------------------------------------------ text generation (not timed)

// generate builds the Zipf-like ASCII text: W words from a vocabulary of V, joined by single spaces
// (identical in every language).
func generate(words int64, vocabulary, seed uint32) []byte {
	bits := uint32(0)
	for uint64(1)<<bits <= uint64(vocabulary) {
		bits++
	}
	buf := make([]byte, 0, words*8)
	var spelling [32]byte
	x := seed
	for w := int64(0); w < words; w++ {
		x ^= x << 13
		x ^= x >> 17
		x ^= x << 5
		k := x % (bits + 1)
		x ^= x << 13
		x ^= x >> 17
		x ^= x << 5
		mask := uint32((uint64(1) << k) - 1)
		id := (x & mask) % vocabulary
		if w > 0 {
			buf = append(buf, ' ')
		}
		buf = append(buf, spell(id, spelling[:0])...)
	}
	return buf
}

func spell(id uint32, s []byte) []byte {
	x := id
	for {
		s = append(s, byte('a'+x%26))
		x /= 26
		if x == 0 {
			break
		}
	}
	for k := uint32(0); k < id%6; k++ {
		s = append(s, byte('a'+(id+k)%26))
	}
	return s
}

// ------------------------------------------------------------------ measured section

// chunkBounds splits at word starts: nominal len*t/T moved to just after the next space.
func chunkBounds(length int, isSpace func(int) bool, threads int) []int {
	bounds := make([]int, threads+1)
	for t := 1; t < threads; t++ {
		pos := int(int64(length) * int64(t) / int64(threads))
		for pos < length && !isSpace(pos) {
			pos++
		}
		if pos < length {
			pos++
		}
		bounds[t] = pos
	}
	bounds[threads] = length
	return bounds
}

// runParallel runs every job on its own goroutine (a single job runs on the caller).
func runParallel(jobs []func()) {
	if len(jobs) == 1 {
		jobs[0]()
		return
	}
	var wg sync.WaitGroup
	wg.Add(len(jobs))
	for _, job := range jobs {
		go func(job func()) {
			defer wg.Done()
			job()
		}(job)
	}
	wg.Wait()
}

type result struct {
	distinct int64
	total    int64
	top      [10]int64
}

// run counts all chunks in parallel, merges and finds the 10 highest counts.
// The text is a string for builtin and a byte slice for openaddressing.
func run(textString string, textBytes []byte, threads int, report bool) result {
	total := threads + 1
	progress := func(done int) {
		if report {
			fmt.Printf("PROGRESS %d %d\n", done, total)
		}
	}
	progress(0)

	var r result
	var counts []int
	if textBytes == nil {
		bounds := chunkBounds(len(textString), func(i int) bool { return textString[i] == ' ' }, threads)
		maps := make([]map[string]int, threads)
		jobs := make([]func(), 0, threads)
		for t := 0; t < threads; t++ {
			t, lo, hi := t, bounds[t], bounds[t+1]
			jobs = append(jobs, func() { maps[t] = countBuiltin(textString[lo:hi]) })
		}
		runParallel(jobs)
		progress(threads)

		merged := maps[0]
		for t := 1; t < threads; t++ {
			for word, c := range maps[t] {
				merged[word] += c
			}
		}

		type entry struct {
			word  string
			count int
		}
		entries := make([]entry, 0, len(merged))
		for word, c := range merged {
			entries = append(entries, entry{word, c})
		}
		sort.Slice(entries, func(i, j int) bool { return entries[i].count > entries[j].count })
		r.distinct = int64(len(merged))
		counts = make([]int, len(entries))
		for i, e := range entries {
			counts[i] = e.count
		}
	} else {
		bounds := chunkBounds(len(textBytes), func(i int) bool { return textBytes[i] == ' ' }, threads)
		tables := make([]*openAddressingTable, threads)
		jobs := make([]func(), 0, threads)
		for t := 0; t < threads; t++ {
			t, lo, hi := t, bounds[t], bounds[t+1]
			jobs = append(jobs, func() { tables[t] = countOpenAddressing(textBytes, lo, hi) })
		}
		runParallel(jobs)
		progress(threads)

		merged := tables[0]
		for t := 1; t < threads; t++ {
			merged.mergeFrom(tables[t], textBytes)
		}
		counts = merged.counts()
		sort.Sort(sort.Reverse(sort.IntSlice(counts)))
		r.distinct = int64(merged.size)
	}

	for _, c := range counts {
		r.total += int64(c)
	}
	for k := 0; k < 10 && k < len(counts); k++ {
		r.top[k] = int64(counts[k])
	}
	progress(total)
	return r
}

// <strategy:builtin>
// What a typical developer writes: strings.Fields to split the text and a map[string]int to count.
// The words are substrings of the text (no copies), but the map grows and rehashes as it fills.
//
//go:noinline
func countBuiltin(chunk string) map[string]int {
	counts := make(map[string]int)
	for _, word := range strings.Fields(chunk) {
		counts[word]++
	}
	return counts
}

// </strategy:builtin>

// <strategy:openaddressing>
// The same hand-written hash table in every language: FNV-1a hash, power-of-two capacity, linear probing,
// load factor 0.5. Keys are (start, length) pairs pointing into the text bytes — no string per word.
//
//go:noinline
func countOpenAddressing(text []byte, start, end int) *openAddressingTable {
	table := newOpenAddressingTable()
	i := start
	for i < end {
		for i < end && text[i] == ' ' {
			i++
		}
		if i >= end {
			break
		}
		wordStart := i
		h := uint32(2166136261)
		for i < end && text[i] != ' ' {
			h ^= uint32(text[i])
			h *= 16777619
			i++
		}
		table.add(text, int32(wordStart), int32(i-wordStart), h, 1)
	}
	return table
}

type openAddressingTable struct {
	keyStart []int32
	keyLen   []int32
	hash     []uint32
	count    []int32
	size     int
}

func newOpenAddressingTable() *openAddressingTable {
	const capacity = 1024
	return &openAddressingTable{
		keyStart: make([]int32, capacity),
		keyLen:   make([]int32, capacity),
		hash:     make([]uint32, capacity),
		count:    make([]int32, capacity),
	}
}

func (t *openAddressingTable) add(text []byte, start, length int32, h uint32, amount int32) {
	mask := uint32(len(t.keyLen) - 1)
	i := h & mask
	for {
		l := t.keyLen[i]
		if l == 0 {
			if t.size*2 > len(t.keyLen) {
				t.grow()
				t.add(text, start, length, h, amount)
				return
			}
			t.keyStart[i] = start
			t.keyLen[i] = length
			t.hash[i] = h
			t.count[i] = amount
			t.size++
			return
		}
		if t.hash[i] == h && l == length {
			s := t.keyStart[i]
			if bytes.Equal(text[s:s+length], text[start:start+length]) {
				t.count[i] += amount
				return
			}
		}
		i = (i + 1) & mask
	}
}

func (t *openAddressingTable) mergeFrom(other *openAddressingTable, text []byte) {
	for i, l := range other.keyLen {
		if l != 0 {
			t.add(text, other.keyStart[i], l, other.hash[i], other.count[i])
		}
	}
}

func (t *openAddressingTable) counts() []int {
	counts := make([]int, 0, t.size)
	for i, l := range t.keyLen {
		if l != 0 {
			counts = append(counts, int(t.count[i]))
		}
	}
	return counts
}

func (t *openAddressingTable) grow() {
	oldStart, oldLen, oldHash, oldCount := t.keyStart, t.keyLen, t.hash, t.count
	capacity := len(oldLen) * 2
	t.keyStart = make([]int32, capacity)
	t.keyLen = make([]int32, capacity)
	t.hash = make([]uint32, capacity)
	t.count = make([]int32, capacity)
	mask := uint32(capacity - 1)
	for j, l := range oldLen {
		if l == 0 {
			continue
		}
		i := oldHash[j] & mask
		for t.keyLen[i] != 0 {
			i = (i + 1) & mask
		}
		t.keyStart[i] = oldStart[j]
		t.keyLen[i] = l
		t.hash[i] = oldHash[j]
		t.count[i] = oldCount[j]
	}
}

// </strategy:openaddressing>

// makeText returns the text in the form the strategy works on (string for builtin, bytes otherwise).
func makeText(o options, words int64) (string, []byte) {
	b := generate(words, o.vocabulary, o.seed)
	if o.strategy == "builtin" {
		return string(b), nil
	}
	return "", b
}

func main() {
	o, err := parseArgs(os.Args[1:])
	if err != nil {
		fmt.Fprintln(os.Stderr, "ERROR", err)
		os.Exit(2)
	}
	if o.threads > runtime.GOMAXPROCS(0) {
		runtime.GOMAXPROCS(o.threads)
	}

	fmt.Println("READY")

	// Warm-up: the full measured section on a small text (same strategy and thread count), twice, so
	// one-time runtime work (goroutine/thread creation, map code paths) is excluded.
	for round := 0; round < 2; round++ {
		ws, wb := makeText(o, 20000)
		run(ws, wb, o.threads, false)
	}

	var stats runtime.MemStats
	runtime.GC()
	runtime.GC()
	runtime.ReadMemStats(&stats)
	heapBefore := int64(stats.HeapAlloc)
	allocatedBefore := stats.TotalAlloc

	textString, textBytes := makeText(o, o.words)

	runtime.ReadMemStats(&stats)
	gcBefore, pauseBefore := stats.NumGC, stats.PauseTotalNs
	cpuBefore := cpuTimeNs()
	start := nowNs()
	r := run(textString, textBytes, o.threads, true)
	elapsed := nowNs() - start
	cpuAfter := cpuTimeNs()
	runtime.ReadMemStats(&stats)
	gcCount, gcPause := stats.NumGC-gcBefore, stats.PauseTotalNs-pauseBefore

	valid := r.total == o.words && (o.words == 0 || r.distinct > 0)
	checksum := r.distinct * 100000000
	for k := 0; k < 10; k++ {
		checksum += int64(k+1) * r.top[k]
	}

	allocatedAfter := stats.TotalAlloc
	// The text is no longer referenced (Go's liveness analysis ends it here), so it can be collected.
	runtime.GC()
	runtime.GC()
	runtime.ReadMemStats(&stats)
	heapAfter := int64(stats.HeapAlloc)

	peak := ""
	if p := peakMemoryBytes(); p > 0 {
		peak = fmt.Sprintf(",\"peakMemoryBytes\":%d", p)
	}
	fmt.Printf("RESULT {\"protocol\":1,\"language\":\"go\",\"runtime\":%s,\"threads\":%d,\"operations\":%d,\"checksum\":%d,\"valid\":%t,\"elapsedNs\":%d,\"cpuTimeNs\":%d,\"gcCount\":%d,\"gcPauseNs\":%d%s,\"heapBeforeBytes\":%d,\"heapAfterBytes\":%d,\"leakedBytes\":%d,\"allocatedBytes\":%d}\n",
		strconv.Quote(runtime.Version()), o.threads, o.words, checksum, valid,
		elapsed, cpuAfter-cpuBefore, gcCount, gcPause, peak, heapBefore, heapAfter, heapAfter-heapBefore,
		allocatedAfter-allocatedBefore)
}
