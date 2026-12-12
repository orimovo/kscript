package main

import "fmt"

func main() {
	numbers := make([]int, 1500)
	for i := range numbers {
		numbers[i] = i
	}
	for i, a := range numbers {
		for _, b := range numbers[i+1:] {
			if a+b == 2997 {
				fmt.Println(a, b)
				return
			}
		}
	}
}
