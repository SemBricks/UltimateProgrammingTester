// Custom test harness — Go. Do not edit: your code goes in user.go.
// Keep compatible with Go 1.18.
package main

import (
	"fmt"
	"os"
	"runtime"
	"strconv"
	"strings"
	"sync"
)

func parseInt(text, name string, min, max int64) (int64, error) {
	v, err := strconv.ParseInt(text, 10, 64)
	if err != nil || v < min || v > max {
		return 0, fmt.Errorf("%s must be an integer between %d and %d", name, min, max)
	}
	return v, nil
}

func parseArgs(args []string) (n int64, threads int, err error) {
	n, threads = 1, 1
	for i := 0; i < len(args); i++ {
		switch args[i] {
		case "--threads":
			if i+1 >= len(args) {
				return 0, 0, fmt.Errorf("--threads needs a value")
			}
			i++
			t, e := parseInt(args[i], "threads", 1, 4096)
			if e != nil {
				return 0, 0, e
			}
			threads = int(t)
		case "--param":
			if i+1 >= len(args) {
				return 0, 0, fmt.Errorf("--param needs key=value")
			}
			i++
			kv := strings.SplitN(args[i], "=", 2)
			if len(kv) != 2 || kv[0] != "n" {
				return 0, 0, fmt.Errorf("unknown parameter '%s'", args[i])
			}
			v, e := parseInt(kv[1], "n", 1, 1000000000000)
			if e != nil {
				return 0, 0, e
			}
			n = v
		default:
			return 0, 0, fmt.Errorf("unknown argument '%s'", args[i])
		}
	}
	return n, threads, nil
}

// execute runs work on `threads` goroutines at once and adds up the results (wrapping 64-bit).
func execute(n int64, threads int) int64 {
	results := make([]int64, threads)
	var wg sync.WaitGroup
	wg.Add(threads)
	for t := 0; t < threads; t++ {
		go func(index int) {
			defer wg.Done()
			results[index] = work(n, index, threads)
		}(t)
	}
	wg.Wait()
	var sum int64
	for _, r := range results {
		sum += r
	}
	return sum
}

func main() {
	n, threads, err := parseArgs(os.Args[1:])
	if err != nil {
		fmt.Fprintln(os.Stderr, "ERROR", err)
		os.Exit(2)
	}
	runtime.GOMAXPROCS(threads + 1)

	fmt.Println("READY")

	// Warm-up so one-time runtime allocations (per-processor structures, goroutines) are not counted as leaks.
	small := n
	if small > 1000 {
		small = 1000
	}
	work(small, 0, 1)
	for round := 0; round < 2; round++ {
		execute(small, threads)
	}

	var stats runtime.MemStats
	runtime.GC()
	runtime.GC()
	runtime.ReadMemStats(&stats)
	heapBefore := int64(stats.HeapAlloc)
	allocatedBefore := stats.TotalAlloc
	fmt.Println("PROGRESS 0 1")

	cpuBefore := cpuTimeNs()
	gcCountBefore, gcPauseBefore := gcTotals()
	start := nowNs()
	checksum := execute(n, threads)
	elapsed := nowNs() - start
	gcCountAfter, gcPauseAfter := gcTotals()
	cpuAfter := cpuTimeNs()

	fmt.Println("PROGRESS 1 1")
	runtime.ReadMemStats(&stats)
	allocatedAfter := stats.TotalAlloc
	runtime.GC()
	runtime.GC()
	runtime.ReadMemStats(&stats)
	heapAfter := int64(stats.HeapAlloc)

	peak := ""
	if p := peakMemoryBytes(); p > 0 {
		peak = fmt.Sprintf(",\"peakMemoryBytes\":%d", p)
	}
	fmt.Printf("RESULT {\"protocol\":1,\"language\":\"go\",\"runtime\":%s,\"threads\":%d,\"operations\":%d,\"checksum\":%d,\"valid\":true,\"elapsedNs\":%d,\"cpuTimeNs\":%d,\"gcCount\":%d,\"gcPauseNs\":%d%s,\"heapBeforeBytes\":%d,\"heapAfterBytes\":%d,\"leakedBytes\":%d,\"allocatedBytes\":%d}\n",
		strconv.Quote(runtime.Version()), threads, n, checksum,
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
