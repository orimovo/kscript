package main

import (
	"fmt"
	"strings"
)

func main() {
	// A builder, as Go code would grow a long text: += copies the whole text each time.
	var b strings.Builder
	for i := 0; i < 200000; i++ {
		fmt.Fprintf(&b, "word%d ", i%100)
	}
	text := b.String()
	words := strings.Split(strings.TrimSpace(text), " ")
	letters := 0
	for _, w := range words {
		letters += len(w)
	}
	fmt.Printf("%d %d %t\n", len(words), letters, strings.Contains(strings.ToUpper(text), "WORD99"))
}
