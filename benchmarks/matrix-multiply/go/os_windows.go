//go:build windows

package main

import (
	"syscall"
	"unsafe"
)

type processMemoryCounters struct {
	cb                         uint32
	pageFaultCount             uint32
	peakWorkingSetSize         uintptr
	workingSetSize             uintptr
	quotaPeakPagedPoolUsage    uintptr
	quotaPagedPoolUsage        uintptr
	quotaPeakNonPagedPoolUsage uintptr
	quotaNonPagedPoolUsage     uintptr
	pagefileUsage              uintptr
	peakPagefileUsage          uintptr
}

var (
	kernel32                      = syscall.NewLazyDLL("kernel32.dll")
	procGetProcessMemoryInfo      = kernel32.NewProc("K32GetProcessMemoryInfo")
	procQueryPerformanceCounter   = kernel32.NewProc("QueryPerformanceCounter")
	procQueryPerformanceFrequency = kernel32.NewProc("QueryPerformanceFrequency")
	qpcFrequency                  int64
)

func init() {
	procQueryPerformanceFrequency.Call(uintptr(unsafe.Pointer(&qpcFrequency)))
}

// nowNs is a high-resolution monotonic timestamp. Go's own monotonic clock on Windows only
// advances in ~0.5–1 ms steps, which is too coarse for short benchmark runs.
func nowNs() int64 {
	var counter int64
	procQueryPerformanceCounter.Call(uintptr(unsafe.Pointer(&counter)))
	if qpcFrequency <= 0 {
		return 0
	}
	return counter/qpcFrequency*1000000000 + counter%qpcFrequency*1000000000/qpcFrequency
}

// peakMemoryBytes returns the peak working set of this process.
func peakMemoryBytes() uint64 {
	handle, err := syscall.GetCurrentProcess()
	if err != nil {
		return 0
	}
	var c processMemoryCounters
	c.cb = uint32(unsafe.Sizeof(c))
	r, _, _ := procGetProcessMemoryInfo.Call(uintptr(handle), uintptr(unsafe.Pointer(&c)), uintptr(c.cb))
	if r == 0 {
		return 0
	}
	return uint64(c.peakWorkingSetSize)
}

// cpuTimeNs returns user + kernel CPU time of all threads of this process.
func cpuTimeNs() int64 {
	handle, err := syscall.GetCurrentProcess()
	if err != nil {
		return 0
	}
	var creation, exit, kernel, user syscall.Filetime
	if syscall.GetProcessTimes(handle, &creation, &exit, &kernel, &user) != nil {
		return 0
	}
	ticks := func(f syscall.Filetime) int64 { return int64(f.HighDateTime)<<32 | int64(f.LowDateTime) }
	return (ticks(kernel) + ticks(user)) * 100
}
