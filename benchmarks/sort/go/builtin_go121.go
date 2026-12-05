//go:build go1.21

package main

import "slices"

// sortInt32s is the standard library's generic pattern-defeating quicksort (Go 1.21+).
func sortInt32s(a []int32) {
	slices.Sort(a)
}
