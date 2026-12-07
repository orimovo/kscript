package main

import "fmt"

func filter(items []int, keep func(int) bool) []int {
	out := []int{}
	for _, n := range items {
		if keep(n) {
			out = append(out, n)
		}
	}
	return out
}

func mapped(items []int, change func(int) int) []int {
	out := make([]int, 0, len(items))
	for _, n := range items {
		out = append(out, change(n))
	}
	return out
}

func main() {
	numbers := []int{}
	for i := 0; i < 1000000; i++ {
		numbers = append(numbers, i)
	}
	evens := mapped(filter(numbers, func(n int) bool { return n%2 == 0 }), func(n int) int { return n * 3 })
	sum, max := 0, numbers[0]
	for _, n := range evens {
		sum += n
	}
	for _, n := range numbers {
		if n > max {
			max = n
		}
	}
	fmt.Printf("%d %d %d\n", len(numbers), sum, max)
}
