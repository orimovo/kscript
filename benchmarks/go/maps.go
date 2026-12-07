package main

import (
	"fmt"
	"strconv"
)

func main() {
	counts := map[string]int{}
	for i := 0; i < 500000; i++ {
		counts["k"+strconv.Itoa(i%50000)]++
	}
	found := 0
	for i := 0; i < 500000; i++ {
		found += counts["k"+strconv.Itoa(i%50000)]
	}
	fmt.Printf("%d %d\n", len(counts), found)
}
