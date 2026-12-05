//go:build !windows

package main

import (
	"os"
	"strconv"
	"strings"
	"syscall"
	"time"
)

var processStart = time.Now()

// nowNs is a monotonic timestamp in nanoseconds (Go's monotonic clock is precise on Unix).
func nowNs() int64 {
	return int64(time.Since(processStart))
}

// cpuTimeNs returns user + system CPU time of all threads of this process.
func cpuTimeNs() int64 {
	var ru syscall.Rusage
	if syscall.Getrusage(syscall.RUSAGE_SELF, &ru) != nil {
		return 0
	}
	return syscall.TimevalToNsec(ru.Utime) + syscall.TimevalToNsec(ru.Stime)
}

// peakMemoryBytes reads VmHWM (peak resident set) on Linux; 0 elsewhere (the field is then omitted).
func peakMemoryBytes() uint64 {
	data, err := os.ReadFile("/proc/self/status")
	if err != nil {
		return 0
	}
	for _, line := range strings.Split(string(data), "\n") {
		if strings.HasPrefix(line, "VmHWM:") {
			fields := strings.Fields(line)
			if len(fields) >= 2 {
				if kb, err := strconv.ParseUint(fields[1], 10, 64); err == nil {
					return kb * 1024
				}
			}
		}
	}
	return 0
}
