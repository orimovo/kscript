package main

import "fmt"

func main() {
	limit := 2000000
	composite := []bool{}
	for i := 0; i <= limit; i++ {
		composite = append(composite, false)
	}
	count := 0
	for i := 2; i <= limit; i++ {
		if composite[i] {
			continue
		}
		count++
		for j := i * i; j <= limit; j += i {
			composite[j] = true
		}
	}
	fmt.Println(count)
}
