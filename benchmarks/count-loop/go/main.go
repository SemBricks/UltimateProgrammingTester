// Count loop benchmark — Go implementation.
// Keep compatible with Go 1.18+ so every selectable Go version can build it. No cgo, no modules.
package main

import (
	"fmt"
	"io"
	"os"
	"runtime"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

type options struct {
	threads uint64
	x       uint64
	y       uint64
	opaque  bool
}

func parseUint(text, name string, min, max uint64) (uint64, error) {
	v, err := strconv.ParseUint(text, 10, 64)
	if err != nil || v < min || v > max {
		return 0, fmt.Errorf("%s must be an integer between %d and %d", name, min, max)
	}
	return v, nil
}

func parseArgs(args []string) (options, error) {
	o := options{threads: 1, x: 1000000, y: 1000000, opaque: true}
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
			o.threads = v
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
			var err error
			switch key {
			case "x":
				o.x, err = parseUint(value, "x", 1, 1000000000)
			case "y":
				o.y, err = parseUint(value, "y", 1, 1000000000)
			case "mode":
				switch value {
				case "opaque":
					o.opaque = true
				case "plain":
					o.opaque = false
				default:
					err = fmt.Errorf("unknown mode '%s'", value)
				}
			default:
				err = fmt.Errorf("unknown parameter '%s'", key)
			}
			if err != nil {
				return o, err
			}
		default:
			return o, fmt.Errorf("unknown argument '%s'", args[i])
		}
	}
	return o, nil
}

// <strategy:opaque>
// Go has no volatile. Every increment reads and writes the counter through a pointer to a
// heap slot; the Go compiler does not keep memory behind a pointer in a register across
// iterations, so each iteration performs a real load + store (no atomics, no fences) —
// the same work as the volatile versions in C# and Rust.
//
//go:noinline
func countOpaque(from, to, y uint64, slot *uint64, progress *uint64) uint64 {
	for i := from; i < to; i++ {
		for j := uint64(0); j < y; j++ {
			*slot = *slot + 1
		}
		atomic.AddUint64(progress, 1)
	}
	return *slot
}

// </strategy:opaque>

// <strategy:plain>
// Ordinary counter: the optimizer is free to do whatever it can.
//
//go:noinline
func countPlain(from, to, y uint64, progress *uint64) uint64 {
	var counter uint64
	for i := from; i < to; i++ {
		for j := uint64(0); j < y; j++ {
			counter++
		}
		atomic.AddUint64(progress, 1)
	}
	return counter
}

// </strategy:plain>

func execute(o options, x, y uint64, report io.Writer) uint64 {
	var progress uint64
	partials := make([]uint64, o.threads)
	var wg sync.WaitGroup
	done := make(chan struct{})
	for t := uint64(0); t < o.threads; t++ {
		from := x * t / o.threads
		to := x * (t + 1) / o.threads
		wg.Add(1)
		go func(index, from, to uint64) {
			defer wg.Done()
			if o.opaque {
				// 128-byte padded slot per goroutine: avoids false sharing between threads.
				slot := make([]uint64, 16)
				partials[index] = countOpaque(from, to, y, &slot[8], &progress)
			} else {
				partials[index] = countPlain(from, to, y, &progress)
			}
		}(t, from, to)
	}
	go func() {
		wg.Wait()
		close(done)
	}()

	ticker := time.NewTicker(250 * time.Millisecond)
	defer ticker.Stop()
	for running := true; running; {
		select {
		case <-done:
			running = false
		case <-ticker.C:
		}
		fmt.Fprintf(report, "PROGRESS %d %d\n", atomic.LoadUint64(&progress), x)
	}

	var total uint64
	for _, p := range partials {
		total += p
	}
	return total
}

func main() {
	o, err := parseArgs(os.Args[1:])
	if err != nil {
		fmt.Fprintln(os.Stderr, "ERROR", err)
		os.Exit(2)
	}
	runtime.GOMAXPROCS(int(o.threads) + 1) // workers + progress reporter

	fmt.Println("READY")

	// Warm-up (including the progress-reporting path) so one-time runtime allocations are not
	// counted as leaks. The Go runtime lazily allocates per-processor structures the first time a
	// processor runs a goroutine, so the warm-up keeps every worker busy long enough to run in parallel.
	for round := 0; round < 2; round++ {
		execute(o, o.threads, 2000000, io.Discard)
	}

	var stats runtime.MemStats
	runtime.GC()
	runtime.GC()
	runtime.ReadMemStats(&stats)
	heapBefore := int64(stats.HeapAlloc)
	allocatedBefore := stats.TotalAlloc

	cpuBefore := cpuTimeNs()
	gcCountBefore, gcPauseBefore := gcTotals()
	start := nowNs()
	checksum := execute(o, o.x, o.y, os.Stdout)
	elapsed := nowNs() - start
	gcCountAfter, gcPauseAfter := gcTotals()
	cpuAfter := cpuTimeNs()

	runtime.ReadMemStats(&stats)
	allocatedAfter := stats.TotalAlloc
	runtime.GC()
	runtime.GC() // second cycle frees objects that only became unreachable during the first
	runtime.ReadMemStats(&stats)
	// Note: the Go runtime never frees goroutine (g) and OS-thread (m) descriptors; it keeps them
	// for reuse. If the scheduler needed a few more OS threads during the measured run than during
	// the warm-up, those descriptors (a few KB) appear here as retained heap.
	heapAfter := int64(stats.HeapAlloc)

	operations := o.x * o.y
	peak := ""
	if p := peakMemoryBytes(); p > 0 {
		peak = fmt.Sprintf(",\"peakMemoryBytes\":%d", p)
	}
	fmt.Printf("RESULT {\"protocol\":1,\"language\":\"go\",\"runtime\":%s,\"threads\":%d,\"operations\":%d,\"checksum\":%d,\"valid\":%t,\"elapsedNs\":%d,\"cpuTimeNs\":%d,\"gcCount\":%d,\"gcPauseNs\":%d%s,\"heapBeforeBytes\":%d,\"heapAfterBytes\":%d,\"leakedBytes\":%d,\"allocatedBytes\":%d}\n",
		strconv.Quote(runtime.Version()), o.threads, operations, checksum, checksum == operations,
		elapsed, cpuAfter-cpuBefore, gcCountAfter-gcCountBefore, gcPauseAfter-gcPauseBefore, peak, heapBefore, heapAfter, heapAfter-heapBefore,
		allocatedAfter-allocatedBefore)
}

// gcTotals returns the number of completed garbage collections and their total stop-the-world
// pause time in nanoseconds (see benchmarks/README.md).
func gcTotals() (uint32, uint64) {
	var s runtime.MemStats
	runtime.ReadMemStats(&s)
	return s.NumGC, s.PauseTotalNs
}
