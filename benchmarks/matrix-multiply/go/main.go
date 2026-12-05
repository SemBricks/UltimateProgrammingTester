// Matrix multiplication benchmark — Go implementation. See ../SPEC.md.
// Keep compatible with Go 1.18+ so every selectable Go version can build it. No cgo, no modules.
// Plain loops over flat []float64 slices: no libraries, no assembly — the compiler does its normal job.
package main

import (
	"fmt"
	"os"
	"runtime"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

const block = 64

const (
	naive = iota
	ikj
	blocked
)

type options struct {
	threads  int
	n        int
	seed     uint32
	strategy int
}

var rowsDone int64

func parseUint(text, name string, min, max uint64) (uint64, error) {
	v, err := strconv.ParseUint(text, 10, 64)
	if err != nil || v < min || v > max {
		return 0, fmt.Errorf("%s must be an integer between %d and %d", name, min, max)
	}
	return v, nil
}

func parseArgs(args []string) (options, error) {
	o := options{threads: 1, n: 1024, seed: 42, strategy: ikj}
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
				v, err := parseUint(value, "n", 1, 4096)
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
			case "strategy":
				switch value {
				case "naive":
					o.strategy = naive
				case "ikj":
					o.strategy = ikj
				case "blocked":
					o.strategy = blocked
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

// generate fills A, then B, from xorshift32 with (next() % 17) - 8; C is all zeros.
func generate(n int, seed uint32) (a, b, c []float64) {
	size := n * n
	a = make([]float64, size)
	b = make([]float64, size)
	c = make([]float64, size)
	x := seed
	for i := range a {
		x ^= x << 13
		x ^= x >> 17
		x ^= x << 5
		a[i] = float64(int32(x%17) - 8)
	}
	for i := range b {
		x ^= x << 13
		x ^= x >> 17
		x ^= x << 5
		b[i] = float64(int32(x%17) - 8)
	}
	return a, b, c
}

// verify returns checksum = Σ C[i][j] · ((i·31 + j·17) % 13 + 1) and whether every value is a whole number.
func verify(c []float64, n int) (int64, bool) {
	var checksum int64
	valid := true
	for i := 0; i < n; i++ {
		row := c[i*n : i*n+n]
		for j, v := range row {
			whole := int64(v)
			if float64(whole) != v {
				valid = false
			}
			checksum += whole * ((int64(i)*31+int64(j)*17)%13 + 1)
		}
	}
	return checksum, valid
}

// ------------------------------------------------------------------ measured section

// multiply lets goroutine t compute rows [N·t/T, N·(t+1)/T); the caller reports progress every 250 ms.
func multiply(a, b, c []float64, n, threads, strategy int, report bool) {
	atomic.StoreInt64(&rowsDone, 0)
	if report {
		fmt.Printf("PROGRESS 0 %d\n", n)
	}
	var wg sync.WaitGroup
	wg.Add(threads)
	for t := 0; t < threads; t++ {
		rowStart := int(int64(n) * int64(t) / int64(threads))
		rowEnd := int(int64(n) * int64(t+1) / int64(threads))
		go func() {
			defer wg.Done()
			switch strategy {
			case naive:
				multiplyNaive(a, b, c, n, rowStart, rowEnd)
			case ikj:
				multiplyIkj(a, b, c, n, rowStart, rowEnd)
			default:
				multiplyBlocked(a, b, c, n, rowStart, rowEnd)
			}
		}()
	}
	if !report {
		wg.Wait()
		return
	}
	finished := make(chan struct{})
	go func() {
		wg.Wait()
		close(finished)
	}()
	ticker := time.NewTicker(250 * time.Millisecond)
	defer ticker.Stop()
	for {
		select {
		case <-finished:
			fmt.Printf("PROGRESS %d %d\n", n, n)
			return
		case <-ticker.C:
			fmt.Printf("PROGRESS %d %d\n", atomic.LoadInt64(&rowsDone), n)
		}
	}
}

// <strategy:naive>
// Textbook i-j-k order: the inner loop walks B column by column (stride N), so for large N
// almost every B access is a cache miss.
//
//go:noinline
func multiplyNaive(a, b, c []float64, n, rowStart, rowEnd int) {
	for i := rowStart; i < rowEnd; i++ {
		rowA := a[i*n : i*n+n]
		rowC := c[i*n : i*n+n]
		for j := 0; j < n; j++ {
			sum := 0.0
			bIndex := j
			for k := 0; k < n; k++ {
				sum += rowA[k] * b[bIndex]
				bIndex += n
			}
			rowC[j] = sum
		}
		atomic.AddInt64(&rowsDone, 1)
	}
}

// </strategy:naive>

// <strategy:ikj>
// Same work in i-k-j order: every slice is read row by row, and the inner loop is a simple
// "c[j] += a * b[j]" over two equally long row slices (bounds checks can be eliminated).
//
//go:noinline
func multiplyIkj(a, b, c []float64, n, rowStart, rowEnd int) {
	for i := rowStart; i < rowEnd; i++ {
		rowA := a[i*n : i*n+n]
		rowC := c[i*n : i*n+n]
		for k, aik := range rowA {
			rowB := b[k*n : k*n+n]
			rowB = rowB[:len(rowC)]
			for j := range rowC {
				rowC[j] += aik * rowB[j]
			}
		}
		atomic.AddInt64(&rowsDone, 1)
	}
}

// </strategy:ikj>

// <strategy:blocked>
// Tiled i-k-j with 64×64 blocks: each tile of B is reused for 64 rows while it is still in the CPU cache.
//
//go:noinline
func multiplyBlocked(a, b, c []float64, n, rowStart, rowEnd int) {
	for ii := rowStart; ii < rowEnd; ii += block {
		iEnd := ii + block
		if iEnd > rowEnd {
			iEnd = rowEnd
		}
		for kk := 0; kk < n; kk += block {
			kEnd := kk + block
			if kEnd > n {
				kEnd = n
			}
			for jj := 0; jj < n; jj += block {
				jEnd := jj + block
				if jEnd > n {
					jEnd = n
				}
				for i := ii; i < iEnd; i++ {
					rowC := c[i*n+jj : i*n+jEnd]
					for k := kk; k < kEnd; k++ {
						aik := a[i*n+k]
						rowB := b[k*n+jj : k*n+jEnd]
						rowB = rowB[:len(rowC)]
						for j := range rowC {
							rowC[j] += aik * rowB[j]
						}
					}
				}
			}
		}
		atomic.AddInt64(&rowsDone, int64(iEnd-ii))
	}
}

// </strategy:blocked>

type measurement struct {
	checksum         int64
	valid            bool
	elapsedNs, cpuNs int64
	gcCount          uint32
	gcPauseNs        uint64
}

// measure allocates the matrices (after the caller took the baseline), runs the timed multiplication and
// verifies. The matrices are local, so they are unreachable once it returns.
//
//go:noinline
func measure(o options) measurement {
	a, b, c := generate(o.n, o.seed)
	var stats runtime.MemStats
	runtime.ReadMemStats(&stats)
	gcBefore, pauseBefore := stats.NumGC, stats.PauseTotalNs

	cpuBefore := cpuTimeNs()
	start := nowNs()
	multiply(a, b, c, o.n, o.threads, o.strategy, true)
	elapsed := nowNs() - start
	cpuAfter := cpuTimeNs()
	runtime.ReadMemStats(&stats)

	checksum, valid := verify(c, o.n)
	return measurement{
		checksum:  checksum,
		valid:     valid,
		elapsedNs: elapsed,
		cpuNs:     cpuAfter - cpuBefore,
		gcCount:   stats.NumGC - gcBefore,
		gcPauseNs: stats.PauseTotalNs - pauseBefore,
	}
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

	// Warm-up: a 64×64 multiplication with the same strategy and thread count (goroutine/thread start-up).
	{
		a, b, c := generate(64, o.seed)
		multiply(a, b, c, 64, o.threads, o.strategy, false)
	}

	var stats runtime.MemStats
	runtime.GC()
	runtime.GC()
	runtime.ReadMemStats(&stats)
	heapBefore := int64(stats.HeapAlloc)
	allocatedBefore := stats.TotalAlloc

	m := measure(o)

	runtime.ReadMemStats(&stats)
	allocatedAfter := stats.TotalAlloc
	runtime.GC()
	runtime.GC()
	runtime.ReadMemStats(&stats)
	heapAfter := int64(stats.HeapAlloc)

	n := int64(o.n)
	peak := ""
	if p := peakMemoryBytes(); p > 0 {
		peak = fmt.Sprintf(",\"peakMemoryBytes\":%d", p)
	}
	fmt.Printf("RESULT {\"protocol\":1,\"language\":\"go\",\"runtime\":%s,\"threads\":%d,\"operations\":%d,\"checksum\":%d,\"valid\":%t,\"elapsedNs\":%d,\"cpuTimeNs\":%d,\"gcCount\":%d,\"gcPauseNs\":%d%s,\"heapBeforeBytes\":%d,\"heapAfterBytes\":%d,\"leakedBytes\":%d,\"allocatedBytes\":%d}\n",
		strconv.Quote(runtime.Version()), o.threads, n*n*n, m.checksum, m.valid,
		m.elapsedNs, m.cpuNs, m.gcCount, m.gcPauseNs, peak, heapBefore, heapAfter, heapAfter-heapBefore,
		allocatedAfter-allocatedBefore)
}
