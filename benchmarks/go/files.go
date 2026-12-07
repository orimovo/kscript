package main

import (
	"fmt"
	"os"
	"path/filepath"
	"strconv"
	"strings"
)

func main() {
	path := filepath.Join(os.TempDir(), "go-bench-files.txt")
	lines := []string{}
	for i := 0; i < 200000; i++ {
		lines = append(lines, fmt.Sprintf("%d,line %d", i, i))
	}
	if err := os.WriteFile(path, []byte(strings.Join(lines, "\n")), 0o644); err != nil {
		panic(err)
	}
	data, err := os.ReadFile(path)
	if err != nil {
		panic(err)
	}
	total := 0
	for _, line := range strings.Split(string(data), "\n") {
		n, err := strconv.Atoi(strings.Split(line, ",")[0])
		if err != nil {
			panic(err)
		}
		total += n
	}
	os.Remove(path)
	fmt.Println(total)
}
