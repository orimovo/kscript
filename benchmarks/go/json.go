package main

import (
	"encoding/json"
	"fmt"
)

type person struct {
	ID    int      `json:"id"`
	Name  string   `json:"name"`
	Tags  []string `json:"tags"`
	Score int      `json:"score"`
}

func main() {
	people := []person{}
	for i := 0; i < 100000; i++ {
		people = append(people, person{ID: i, Name: fmt.Sprintf("person %d", i), Tags: []string{"a", "b"}, Score: i * 3})
	}
	text, err := json.Marshal(people)
	if err != nil {
		panic(err)
	}
	// Read back as plain maps, as the scripting languages do: nothing says what shape the text has.
	var back []map[string]any
	if err := json.Unmarshal(text, &back); err != nil {
		panic(err)
	}
	total := 0.0
	for _, p := range back {
		total += p["score"].(float64)
	}
	fmt.Printf("%d %d %.0f\n", len(text), len(back), total)
}
