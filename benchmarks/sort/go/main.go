// Sort benchmark — Go implementation. See ../SPEC.md.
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

type options struct {
	threads   int
	n         int
	seed      uint32
	algorithm string
}

func parseUint(text, name string, min, max uint64) (uint64, error) {
	v, err := strconv.ParseUint(text, 10, 64)
	if err != nil || v < min || v > max {
		return 0, fmt.Errorf("%s must be an integer between %d and %d", name, min, max)
	}
	return v, nil
}

func parseArgs(args []string) (options, error) {
	o := options{threads: 1, n: 10000000, seed: 42}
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
			case "n":
				v, err := parseUint(value, "n", 1, 200000000)
				if err != nil {
					return o, err
				}
				o.n = int(v)
			case "seed":
				v, err := parseUint(value, "seed", 1, 4294967295)
				if err != nil {
					return o, err
				}
				o.seed = uint32(v)
			case "algorithm":
				switch value {
				case "builtin", "quicksort", "mergesort", "radixsort", "bubblesort":
					o.algorithm = value
				default:
					return o, fmt.Errorf("unknown algorithm '%s'", value)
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

// generate fills an array with xorshift32 values shifted to 31 bits (identical in every language).
func generate(n int, seed uint32) []int32 {
	a := make([]int32, n)
	x := seed
	for i := range a {
		x ^= x << 13
		x ^= x >> 17
		x ^= x << 5
		a[i] = int32(x >> 1)
	}
	return a
}

func sum32(a []int32) uint32 {
	var s uint32
	for _, v := range a {
		s += uint32(v)
	}
	return s
}

func isSorted(a []int32) bool {
	for i := 1; i < len(a); i++ {
		if a[i-1] > a[i] {
			return false
		}
	}
	return true
}

func sortChunk(a []int32, lo, hi int, algorithm string) {
	switch algorithm {
	case "quicksort":
		quickSort(a, lo, hi)
	case "mergesort":
		mergeSort(a, lo, hi)
	case "radixsort":
		radixSort(a, lo, hi)
	case "bubblesort":
		bubbleSort(a, lo, hi)
	default:
		sortBuiltin(a, lo, hi)
	}
}

// <strategy:builtin>
// The standard library sort: slices.Sort (pattern-defeating quicksort) on Go 1.21+,
// sort.Sort on older versions (see builtin_*.go).
//
//go:noinline
func sortBuiltin(a []int32, lo, hi int) {
	sortInt32s(a[lo:hi])
}

// </strategy:builtin>

// <strategy:quicksort>
// Identical hand-written quicksort in every language (median-of-three, Hoare-style partition,
// insertion sort below 17 elements, recursion on the smaller side only).
//
//go:noinline
func quickSort(a []int32, lo, hi int) {
	for hi-lo > 16 {
		mid := lo + (hi-lo)/2
		x, y, z := a[lo], a[mid], a[hi-1]
		mn, mx := x, y
		if mn > mx {
			mn, mx = mx, mn
		}
		if mx > z {
			mx = z
		}
		pivot := mn
		if mx > pivot {
			pivot = mx
		}
		i, j := lo, hi-1
		for i <= j {
			for a[i] < pivot {
				i++
			}
			for a[j] > pivot {
				j--
			}
			if i <= j {
				a[i], a[j] = a[j], a[i]
				i++
				j--
			}
		}
		if j+1-lo < hi-i {
			quickSort(a, lo, j+1)
			lo = i
		} else {
			quickSort(a, i, hi)
			hi = j + 1
		}
	}
	for i := lo + 1; i < hi; i++ {
		v := a[i]
		k := i - 1
		for k >= lo && a[k] > v {
			a[k+1] = a[k]
			k--
		}
		a[k+1] = v
	}
}

// </strategy:quicksort>

// <strategy:mergesort>
// Bottom-up merge sort: insertion-sort blocks of 32, then merge runs of doubling width
// between the array and a scratch buffer (allocated here: part of the algorithm's cost).
//
//go:noinline
func mergeSort(a []int32, lo, hi int) {
	n := hi - lo
	if n < 2 {
		return
	}
	for s := lo; s < hi; s += 32 {
		e := s + 32
		if e > hi {
			e = hi
		}
		for i := s + 1; i < e; i++ {
			v := a[i]
			k := i - 1
			for k >= s && a[k] > v {
				a[k+1] = a[k]
				k--
			}
			a[k+1] = v
		}
	}
	tmp := make([]int32, n)
	src := a[lo:hi]
	dst := tmp
	for width := 32; width < n; width *= 2 {
		for left := 0; left < n; left += 2 * width {
			mid := left + width
			if mid > n {
				mid = n
			}
			right := left + 2*width
			if right > n {
				right = n
			}
			i, j, k := left, mid, left
			for i < mid && j < right {
				if src[i] <= src[j] {
					dst[k] = src[i]
					i++
				} else {
					dst[k] = src[j]
					j++
				}
				k++
			}
			for i < mid {
				dst[k] = src[i]
				i++
				k++
			}
			for j < right {
				dst[k] = src[j]
				j++
				k++
			}
		}
		src, dst = dst, src
	}
	if &src[0] == &tmp[0] {
		copy(a[lo:hi], tmp)
	}
}

// </strategy:mergesort>

// <strategy:radixsort>
// LSD radix sort: 4 passes over the bytes of each (non-negative 31-bit) value, counting
// and scattering into a scratch buffer — no comparisons at all.
//
//go:noinline
func radixSort(a []int32, lo, hi int) {
	n := hi - lo
	if n == 0 {
		return
	}
	src := a[lo:hi]
	dst := make([]int32, n)
	var count [256]int
	for shift := uint(0); shift < 32; shift += 8 {
		count = [256]int{}
		for _, v := range src {
			count[(v>>shift)&255]++
		}
		sum := 0
		for b := 0; b < 256; b++ {
			c := count[b]
			count[b] = sum
			sum += c
		}
		for _, v := range src {
			d := (v >> shift) & 255
			dst[count[d]] = v
			count[d]++
		}
		src, dst = dst, src
	}
}

// </strategy:radixsort>

// <strategy:bubblesort>
// Bubble sort with early exit: n² comparisons — only usable for small N.
//
//go:noinline
func bubbleSort(a []int32, lo, hi int) {
	for end := hi; end > lo+1; end-- {
		swapped := false
		for i := lo; i < end-1; i++ {
			if a[i] > a[i+1] {
				a[i], a[i+1] = a[i+1], a[i]
				swapped = true
			}
		}
		if !swapped {
			break
		}
	}
}

// </strategy:bubblesort>

// merge combines src[a:b] and src[b:c] into dst[a:c]; the left run wins ties.
func merge(src []int32, a, b, c int, dst []int32) {
	i, j, k := a, b, a
	for i < b && j < c {
		if src[i] <= src[j] {
			dst[k] = src[i]
			i++
		} else {
			dst[k] = src[j]
			j++
		}
		k++
	}
	k += copy(dst[k:], src[i:b])
	copy(dst[k:], src[j:c])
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

// sortAll sorts T chunks in parallel, then merges them pairwise in parallel rounds.
func sortAll(data, buffer []int32, threads int, algorithm string, report bool) []int32 {
	n := len(data)
	bounds := make([]int, threads+1)
	for t := 0; t <= threads; t++ {
		bounds[t] = int(int64(n) * int64(t) / int64(threads))
	}
	rounds := 0
	for runs := threads; runs > 1; runs = (runs + 1) / 2 {
		rounds++
	}
	total := threads + rounds
	done := 0
	progress := func() {
		if report {
			fmt.Printf("PROGRESS %d %d\n", done, total)
		}
	}
	progress()

	jobs := make([]func(), 0, threads)
	for t := 0; t < threads; t++ {
		lo, hi := bounds[t], bounds[t+1]
		jobs = append(jobs, func() {
			sortChunk(data, lo, hi, algorithm)
		})
	}
	runParallel(jobs)
	done += threads
	progress()

	src, dst := data, buffer
	for len(bounds)-1 > 1 {
		runs := len(bounds) - 1
		newRuns := (runs + 1) / 2
		newBounds := make([]int, newRuns+1)
		merges := make([]func(), 0, newRuns)
		s, d := src, dst
		for r := 0; r < newRuns; r++ {
			a := bounds[2*r]
			newBounds[r] = a
			if 2*r+1 < runs {
				b, c := bounds[2*r+1], bounds[2*r+2]
				merges = append(merges, func() { merge(s, a, b, c, d) })
			} else {
				c := bounds[runs]
				merges = append(merges, func() { copy(d[a:c], s[a:c]) })
			}
		}
		newBounds[newRuns] = n
		runParallel(merges)
		bounds = newBounds
		src, dst = dst, src
		done++
		progress()
	}
	return src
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

	// Warm-up with the same algorithm and thread count so one-time runtime work is excluded.
	for round := 0; round < 2; round++ {
		w := generate(20000, o.seed)
		var wb []int32
		if o.threads > 1 {
			wb = make([]int32, len(w))
		}
		sortAll(w, wb, o.threads, o.algorithm, false)
	}

	var stats runtime.MemStats
	runtime.GC()
	runtime.GC()
	runtime.ReadMemStats(&stats)
	heapBefore := int64(stats.HeapAlloc)
	allocatedBefore := stats.TotalAlloc

	data := generate(o.n, o.seed)
	sumBefore := sum32(data)
	var buffer []int32
	if o.threads > 1 {
		buffer = make([]int32, o.n)
	}

	cpuBefore := cpuTimeNs()
	gcCountBefore, gcPauseBefore := gcTotals()
	start := nowNs()
	sorted := sortAll(data, buffer, o.threads, o.algorithm, true)
	elapsed := nowNs() - start
	gcCountAfter, gcPauseAfter := gcTotals()
	cpuAfter := cpuTimeNs()

	valid := isSorted(sorted) && sum32(sorted) == sumBefore
	checksum := sorted[o.n/2]

	runtime.ReadMemStats(&stats)
	allocatedAfter := stats.TotalAlloc
	data, buffer, sorted = nil, nil, nil
	runtime.GC()
	runtime.GC()
	runtime.ReadMemStats(&stats)
	heapAfter := int64(stats.HeapAlloc)

	peak := ""
	if p := peakMemoryBytes(); p > 0 {
		peak = fmt.Sprintf(",\"peakMemoryBytes\":%d", p)
	}
	fmt.Printf("RESULT {\"protocol\":1,\"language\":\"go\",\"runtime\":%s,\"threads\":%d,\"operations\":%d,\"checksum\":%d,\"valid\":%t,\"elapsedNs\":%d,\"cpuTimeNs\":%d,\"gcCount\":%d,\"gcPauseNs\":%d%s,\"heapBeforeBytes\":%d,\"heapAfterBytes\":%d,\"leakedBytes\":%d,\"allocatedBytes\":%d}\n",
		strconv.Quote(runtime.Version()), o.threads, o.n, checksum, valid,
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
