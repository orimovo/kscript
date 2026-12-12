package main

import "fmt"

func main() {
	numbers := make([]int, 105)
	for i := range numbers {
		numbers[i] = i
	}
	for _, a := range numbers {
		for _, b := range numbers {
			if a == b {
				continue
			}
			for _, c := range numbers {
				if c == a || c == b {
					continue
				}
				if 3*a+2*b+c == 620 {
					fmt.Println(a, b, c)
					return
				}
			}
		}
	}
}
