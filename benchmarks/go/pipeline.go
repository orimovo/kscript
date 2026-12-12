package main

import "fmt"

func main() {
	numbers := make([]int, 1000000)
	for i := range numbers {
		numbers[i] = i
	}
	var sum int64
	for _, n := range numbers {
		if n%2 == 0 {
			sum += int64(n * 3)
		}
	}
	fmt.Println(sum)
}
