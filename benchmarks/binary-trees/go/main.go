// Binary trees benchmark — Go implementation. See ../SPEC.md.
// Keep compatible with Go 1.18+ so every selectable Go version can build it. No cgo, no modules.
package main

import (
	"fmt"
	"os"
	"runtime"
	"strconv"
	"strings"
	"sync"
)

const minDepth = 4

type options struct {
	threads int
	depth   int
	arena   bool
}

func parseUint(text, name string, min, max uint64) (uint64, error) {
	v, err := strconv.ParseUint(text, 10, 64)
	if err != nil || v < min || v > max {
		return 0, fmt.Errorf("%s must be an integer between %d and %d", name, min, max)
	}
	return v, nil
}

func parseArgs(args []string) (options, error) {
	o := options{threads: 1, depth: 18}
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
			case "depth":
				v, err := parseUint(value, "depth", 6, 22)
				if err != nil {
					return o, err
				}
				o.depth = int(v)
			case "strategy":
				switch value {
				case "heap":
					o.arena = false
				case "arena":
					o.arena = true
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

// expectedNodes is the independent formula for the total number of nodes built for depth parameter n.
func expectedNodes(n int) int64 {
	maxDepth := n
	if maxDepth < minDepth+2 {
		maxDepth = minDepth + 2
	}
	nodes := func(d int) int64 { return int64(1)<<(d+1) - 1 }
	total := nodes(maxDepth+1) + nodes(maxDepth)
	for d := minDepth; d <= maxDepth; d += 2 {
		total += int64(1) << (maxDepth - d + minDepth) * nodes(d)
	}
	return total
}

// ------------------------------------------------------------------ measured section

// runParallel runs job(t) for t = 0..threads-1, each on its own goroutine (a single job runs on the caller).
func runParallel(threads int, job func(t int)) {
	if threads == 1 {
		job(0)
		return
	}
	var wg sync.WaitGroup
	wg.Add(threads)
	for t := 0; t < threads; t++ {
		go func(t int) {
			defer wg.Done()
			job(t)
		}(t)
	}
	wg.Wait()
}

type progress struct {
	done, total int
	report      bool
}

func (p *progress) write() {
	if p.report {
		fmt.Printf("PROGRESS %d %d\n", p.done, p.total)
	}
}

func (p *progress) step() {
	p.done++
	p.write()
}

// run executes stretch tree, long-lived tree, all depth levels (in parallel) and the long-lived check.
// It returns the sum of all checks.
func run(n, threads int, arena, report bool) int64 {
	maxDepth := n
	if maxDepth < minDepth+2 {
		maxDepth = minDepth + 2
	}
	p := &progress{total: 3 + (maxDepth-minDepth)/2 + 1, report: report}
	p.write()
	if arena {
		return runArena(maxDepth, threads, p)
	}
	return runHeap(maxDepth, threads, p)
}

func runHeap(maxDepth, threads int, p *progress) int64 {
	checksum := int64(check(bottomUpTree(maxDepth + 1)))
	p.step()

	longLived := bottomUpTree(maxDepth)
	p.step()

	for d := minDepth; d <= maxDepth; d += 2 {
		iterations := int64(1) << (maxDepth - d + minDepth)
		depth := d
		sums := make([]int64, threads)
		runParallel(threads, func(t int) {
			from := iterations * int64(t) / int64(threads)
			to := iterations * int64(t+1) / int64(threads)
			var sum int64
			for i := from; i < to; i++ {
				sum += int64(check(bottomUpTree(depth)))
			}
			sums[t] = sum
		})
		for _, s := range sums {
			checksum += s
		}
		p.step()
	}

	checksum += int64(check(longLived))
	p.step()
	return checksum
}

func runArena(maxDepth, threads int, p *progress) int64 {
	stretch := newArena(maxDepth + 1)
	checksum := int64(checkArena(stretch, bottomUpTreeArena(stretch, maxDepth+1)))
	stretch = nil
	p.step()

	longLived := newArena(maxDepth)
	longLivedRoot := bottomUpTreeArena(longLived, maxDepth)
	p.step()

	// One arena per worker, sized for the largest tree it builds, reused for every tree.
	arenas := make([]*arena, threads)
	for d := minDepth; d <= maxDepth; d += 2 {
		iterations := int64(1) << (maxDepth - d + minDepth)
		depth := d
		sums := make([]int64, threads)
		runParallel(threads, func(t int) {
			if arenas[t] == nil {
				arenas[t] = newArena(maxDepth)
			}
			a := arenas[t]
			from := iterations * int64(t) / int64(threads)
			to := iterations * int64(t+1) / int64(threads)
			var sum int64
			for i := from; i < to; i++ {
				a.next = 0
				sum += int64(checkArena(a, bottomUpTreeArena(a, depth)))
			}
			sums[t] = sum
		})
		for _, s := range sums {
			checksum += s
		}
		p.step()
	}

	checksum += int64(checkArena(longLived, longLivedRoot))
	p.step()
	runtime.KeepAlive(arenas)
	return checksum
}

// <strategy:heap>
// One normal heap object per node: every tree is millions of small objects for the allocator
// and garbage collector. Discarding a tree = dropping the last reference to its root.
type Node struct {
	left, right *Node
}

//go:noinline
func bottomUpTree(depth int) *Node {
	if depth > 0 {
		return &Node{left: bottomUpTree(depth - 1), right: bottomUpTree(depth - 1)}
	}
	return &Node{}
}

//go:noinline
func check(node *Node) int {
	if node.left == nil {
		return 1
	}
	return 1 + check(node.left) + check(node.right)
}

// </strategy:heap>

// <strategy:arena>
// No per-node allocation: nodes live in two int32 slices (index -1 = no child) owned by one goroutine.
// Discarding a tree = resetting next to 0.
type arena struct {
	left, right []int32
	next        int32
}

func newArena(depth int) *arena {
	size := 1<<(depth+1) - 1
	return &arena{left: make([]int32, size), right: make([]int32, size)}
}

//go:noinline
func bottomUpTreeArena(a *arena, depth int) int32 {
	index := a.next
	a.next++
	if depth > 0 {
		a.left[index] = bottomUpTreeArena(a, depth-1)
		a.right[index] = bottomUpTreeArena(a, depth-1)
	} else {
		a.left[index] = -1
		a.right[index] = -1
	}
	return index
}

//go:noinline
func checkArena(a *arena, index int32) int {
	left := a.left[index]
	if left < 0 {
		return 1
	}
	return 1 + checkArena(a, left) + checkArena(a, a.right[index])
}

// </strategy:arena>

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

	// Warm-up: the whole algorithm with depth 6 (same strategy and thread count), twice, so one-time
	// runtime work (goroutine/thread creation, heap growth) is excluded.
	for round := 0; round < 2; round++ {
		run(6, o.threads, o.arena, false)
	}

	var stats runtime.MemStats
	runtime.GC()
	runtime.GC()
	runtime.ReadMemStats(&stats)
	heapBefore := int64(stats.HeapAlloc)
	allocatedBefore := stats.TotalAlloc
	gcBefore, pauseBefore := stats.NumGC, stats.PauseTotalNs

	cpuBefore := cpuTimeNs()
	start := nowNs()
	checksum := run(o.depth, o.threads, o.arena, true)
	elapsed := nowNs() - start
	cpuAfter := cpuTimeNs()
	runtime.ReadMemStats(&stats)
	gcCount, gcPause := stats.NumGC-gcBefore, stats.PauseTotalNs-pauseBefore
	allocatedAfter := stats.TotalAlloc

	// All trees and arenas were local to run(), so they can be collected now.
	// Note: with the heap strategy Go typically reports ~50-110 KB "leaked" here. A heap profile shows this is
	// the runtime's own bookkeeping, not tree nodes: OS-thread structures (runtime.allocm) and GC worker /
	// goroutine records that the runtime creates on demand during heavy collection and keeps for reuse.
	runtime.GC()
	runtime.GC()
	runtime.ReadMemStats(&stats)
	heapAfter := int64(stats.HeapAlloc)

	peak := ""
	if p := peakMemoryBytes(); p > 0 {
		peak = fmt.Sprintf(",\"peakMemoryBytes\":%d", p)
	}
	fmt.Printf("RESULT {\"protocol\":1,\"language\":\"go\",\"runtime\":%s,\"threads\":%d,\"operations\":%d,\"checksum\":%d,\"valid\":%t,\"elapsedNs\":%d,\"cpuTimeNs\":%d,\"gcCount\":%d,\"gcPauseNs\":%d%s,\"heapBeforeBytes\":%d,\"heapAfterBytes\":%d,\"leakedBytes\":%d,\"allocatedBytes\":%d}\n",
		strconv.Quote(runtime.Version()), o.threads, checksum, checksum, checksum == expectedNodes(o.depth),
		elapsed, cpuAfter-cpuBefore, gcCount, gcPause, peak, heapBefore, heapAfter, heapAfter-heapBefore,
		allocatedAfter-allocatedBefore)
}
