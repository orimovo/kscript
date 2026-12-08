// The same three pages as benchmarks/web/kscript, on Go's net/http and html/template.
package main

import (
	"encoding/json"
	"fmt"
	"html/template"
	"net/http"
	"os"
	"strconv"
)

type item struct {
	ID   int
	Name string
}

var list = template.Must(template.New("list").Parse(`<!doctype html>
<html lang="en">
  <head>
    <meta charset="utf-8">
    <title>Items</title>
  </head>
  <body>
    <ul>
{{range .}}      <li>{{.ID}}: {{.Name}}</li>
{{end}}    </ul>
  </body>
</html>
`))

func main() {
	port := os.Getenv("PORT")
	if port == "" {
		port = "8104"
	}
	http.HandleFunc("GET /hello", func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Content-Type", "text/html; charset=utf-8")
		w.Write([]byte("Hello, world!"))
	})
	http.HandleFunc("GET /api/users/{id}", func(w http.ResponseWriter, r *http.Request) {
		id, err := strconv.Atoi(r.PathValue("id"))
		if err != nil {
			http.NotFound(w, r)
			return
		}
		w.Header().Set("Content-Type", "application/json")
		json.NewEncoder(w).Encode(map[string]any{"id": id, "name": fmt.Sprintf("User %d", id), "email": fmt.Sprintf("user%d@example.com", id), "roles": []string{"admin", "editor", "viewer"}, "active": true})
	})
	http.HandleFunc("GET /page", func(w http.ResponseWriter, r *http.Request) {
		items := make([]item, 0, 100)
		for n := 1; n <= 100; n++ {
			items = append(items, item{n, fmt.Sprintf("Item %d", n)})
		}
		w.Header().Set("Content-Type", "text/html; charset=utf-8")
		list.Execute(w, items)
	})
	http.ListenAndServe("127.0.0.1:"+port, nil)
}
