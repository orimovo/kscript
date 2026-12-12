package main

import "fmt"

func main() {
	numbers := make([]int, 1000000)
	for i := range numbers {
		numbers[i] = i
	}
	sum, count := 0, 0
	for _, n := range numbers {
		if n <= 10 {
			continue
		}
		sum += n * 2
		count++
		if count == 5 {
			break
		}
	}
	fmt.Println(sum)
}
