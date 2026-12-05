//go:build !go1.21

package main

import "sort"

type int32Slice []int32

func (s int32Slice) Len() int           { return len(s) }
func (s int32Slice) Less(i, j int) bool { return s[i] < s[j] }
func (s int32Slice) Swap(i, j int)      { s[i], s[j] = s[j], s[i] }

// sortInt32s uses sort.Sort before Go 1.21 (no generic slices package yet).
func sortInt32s(a []int32) {
	sort.Sort(int32Slice(a))
}
