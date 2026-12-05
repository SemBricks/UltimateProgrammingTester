// Recursion benchmark — Go implementation. See ../SPEC.md.
// Keep compatible with Go 1.18+ so every selectable Go version can build it. No cgo, no modules.
// Goroutine stacks grow automatically (up to 1 GB), so deep recursion such as A(3, 12) (~32,766 nested calls)
// needs no stack-size setting.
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

const (
	fibonacci = iota
	ackermann
	explicitStack
)

// ackermannCalls holds the call counts of A(3, m), m = 0..12 (see ../reference/reference.py, c3).
var ackermannCalls = [...]int64{
	15, 106, 541, 2432, 10307, 42438, 172233, 693964, 2785999, 11164370, 44698325, 178875096, 715664091,
}

type options struct {
	threads   int
	fib       int
	ackermann int
	repeat    int
	strategy  int
}

// input is n for fibonacci / explicitstack and m for ackermann.
func (o options) input() int {
	if o.strategy == ackermann {
		return o.ackermann
	}
	return o.fib
}

var repetitionsDone int64

func parseUint(text, name string, min, max uint64) (uint64, error) {
	v, err := strconv.ParseUint(text, 10, 64)
	if err != nil || v < min || v > max {
		return 0, fmt.Errorf("%s must be an integer between %d and %d", name, min, max)
	}
	return v, nil
}

func parseArgs(args []string) (options, error) {
	o := options{threads: 1, fib: 32, ackermann: 9, repeat: 16, strategy: fibonacci}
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
			case "fib":
				v, err := parseUint(value, "fib", 1, 45)
				if err != nil {
					return o, err
				}
				o.fib = int(v)
			case "ackermann":
				v, err := parseUint(value, "ackermann", 0, 12)
				if err != nil {
					return o, err
				}
				o.ackermann = int(v)
			case "repeat":
				v, err := parseUint(value, "repeat", 1, 1024)
				if err != nil {
					return o, err
				}
				o.repeat = int(v)
			case "strategy":
				switch value {
				case "fibonacci":
					o.strategy = fibonacci
				case "ackermann":
					o.strategy = ackermann
				case "explicitstack":
					o.strategy = explicitStack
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

// expected is fib(n) computed with a simple loop, or A(3, m) = 2^(m+3) − 3.
func expected(strategy, input int) int64 {
	if strategy == ackermann {
		return int64(1)<<(input+3) - 3
	}
	return fibLoop(input)
}

func fibLoop(n int) int64 {
	var a, b int64 = 0, 1
	for i := 0; i < n; i++ {
		a, b = b, a+b
	}
	return a
}

// ------------------------------------------------------------------ measured functions

// <strategy:fibonacci>
// Naive recursive Fibonacci: millions of tiny calls, measuring the cost of a function call.
//
//go:noinline
func fib(k int64) int64 {
	if k < 2 {
		return k
	}
	return fib(k-1) + fib(k-2)
}

// </strategy:fibonacci>

// <strategy:ackermann>
// The Ackermann function, called as ack(3, m): very deep recursion (A(3, 12) nests ~32,766 calls).
//
//go:noinline
func ack(m, n int64) int64 {
	if m == 0 {
		return n + 1
	}
	if n == 0 {
		return ack(m-1, 1)
	}
	return ack(m-1, ack(m, n-1))
}

// </strategy:ackermann>

// <strategy:explicitstack>
// The same Fibonacci tree walked with a manual stack instead of recursive calls.
//
//go:noinline
func fibStack(n int64) int64 {
	stack := make([]int64, n+2)
	top := 0
	stack[top] = n
	top++
	var sum int64
	for top > 0 {
		top--
		k := stack[top]
		if k < 2 {
			sum += k
		} else {
			stack[top] = k - 1
			stack[top+1] = k - 2
			top += 2
		}
	}
	return sum
}

// </strategy:explicitstack>

// run computes the function len(inputs) times; goroutine t does repetitions [R·t/T, R·(t+1)/T). The input is
// read from inputs[r] (memory) every time, so the compiler can't compute it once and reuse it.
func run(inputs []int64, threads, strategy int, want int64, report bool) (int64, bool) {
	repeat := len(inputs)
	atomic.StoreInt64(&repetitionsDone, 0)
	if report {
		fmt.Printf("PROGRESS 0 %d\n", repeat)
	}
	sums := make([]int64, threads)
	correct := make([]bool, threads)
	var wg sync.WaitGroup
	wg.Add(threads)
	for t := 0; t < threads; t++ {
		from := int(int64(repeat) * int64(t) / int64(threads))
		to := int(int64(repeat) * int64(t+1) / int64(threads))
		index := t
		go func() {
			defer wg.Done()
			var sum int64
			ok := true
			for r := from; r < to; r++ {
				var value int64
				switch strategy {
				case fibonacci:
					value = fib(inputs[r])
				case ackermann:
					value = ack(3, inputs[r])
				default:
					value = fibStack(inputs[r])
				}
				ok = ok && value == want
				sum += value
				atomic.AddInt64(&repetitionsDone, 1)
			}
			sums[index] = sum
			correct[index] = ok
		}()
	}
	if report {
		finished := make(chan struct{})
		go func() {
			wg.Wait()
			close(finished)
		}()
		ticker := time.NewTicker(250 * time.Millisecond)
	wait:
		for {
			select {
			case <-finished:
				break wait
			case <-ticker.C:
				fmt.Printf("PROGRESS %d %d\n", atomic.LoadInt64(&repetitionsDone), repeat)
			}
		}
		ticker.Stop()
	} else {
		wg.Wait()
	}
	var checksum int64
	allCorrect := true
	for t := 0; t < threads; t++ {
		checksum += sums[t]
		allCorrect = allCorrect && correct[t]
	}
	return checksum, allCorrect
}

func makeInputs(input, repeat int) []int64 {
	inputs := make([]int64, repeat)
	for r := range inputs {
		inputs[r] = int64(input)
	}
	return inputs
}

type measurement struct {
	checksum         int64
	allCorrect       bool
	elapsedNs, cpuNs int64
	gcCount          uint32
	gcPauseNs        uint64
}

//go:noinline
func measure(o options) measurement {
	input := o.input()
	inputs := makeInputs(input, o.repeat)
	want := expected(o.strategy, input)
	var stats runtime.MemStats
	runtime.ReadMemStats(&stats)
	gcBefore, pauseBefore := stats.NumGC, stats.PauseTotalNs

	cpuBefore := cpuTimeNs()
	start := nowNs()
	checksum, allCorrect := run(inputs, o.threads, o.strategy, want, true)
	elapsed := nowNs() - start
	cpuAfter := cpuTimeNs()
	runtime.ReadMemStats(&stats)
	fmt.Printf("PROGRESS %d %d\n", o.repeat, o.repeat)

	return measurement{
		checksum:   checksum,
		allCorrect: allCorrect,
		elapsedNs:  elapsed,
		cpuNs:      cpuAfter - cpuBefore,
		gcCount:    stats.NumGC - gcBefore,
		gcPauseNs:  stats.PauseTotalNs - pauseBefore,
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

	// Warm-up: same strategy and thread count with n = 20 / m = 5 and R = T.
	{
		warm := 20
		if o.strategy == ackermann {
			warm = 5
		}
		run(makeInputs(warm, o.threads), o.threads, o.strategy, expected(o.strategy, warm), false)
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

	input := o.input()
	want := expected(o.strategy, input)
	valid := m.allCorrect && m.checksum == want*int64(o.repeat)
	var calls int64
	if o.strategy == ackermann {
		calls = ackermannCalls[input]
	} else {
		calls = 2*fibLoop(input+1) - 1
	}

	peak := ""
	if p := peakMemoryBytes(); p > 0 {
		peak = fmt.Sprintf(",\"peakMemoryBytes\":%d", p)
	}
	fmt.Printf("RESULT {\"protocol\":1,\"language\":\"go\",\"runtime\":%s,\"threads\":%d,\"operations\":%d,\"checksum\":%d,\"valid\":%t,\"elapsedNs\":%d,\"cpuTimeNs\":%d,\"gcCount\":%d,\"gcPauseNs\":%d%s,\"heapBeforeBytes\":%d,\"heapAfterBytes\":%d,\"leakedBytes\":%d,\"allocatedBytes\":%d}\n",
		strconv.Quote(runtime.Version()), o.threads, calls*int64(o.repeat), m.checksum, valid,
		m.elapsedNs, m.cpuNs, m.gcCount, m.gcPauseNs, peak, heapBefore, heapAfter, heapAfter-heapBefore,
		allocatedAfter-allocatedBefore)
}
