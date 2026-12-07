# Graphs

## Introduction

A graph is a set of nodes and the edges between them: towns and roads, jobs and the jobs they wait for, rooms and doors. Write one as a ```` ```graph ```` block, one edge a line, with `--` for an edge both ways or `->` for one way, and what the edge carries in brackets:

````kscript
$roads = ```graph
  London -- Oxford (57)
  Oxford -- Bath (70)
  London -- Reading (40)
  Reading -- Bath (73)
  ```
$route = $roads->path(from: 'London', to: 'Bath')
echo $route.nodes   // ['London', 'Reading', 'Bath'] because 40 + 73 is the cheapest
echo $route.cost    // 113
````

A graph can be built without a block too. `$plan: graph = []` starts an empty one, `->add('Bath', x: 1, y: 0)` adds a node (with a place, if you like) and `->connect('Bath', 'Leeds', 3)` adds an edge. `as graph` reads a list of pairs `[from, to]`, triples `[from, to, value]` or nodes with their links `[5, [7, 6, 2]]`, and `graph(of: int, edge: Road, directed)` converts each node and edge as it goes in. `@graph(grid: $rows, open: '.')` makes a graph of the open cells of a grid, and `@graph(Office)` reads a mask's drawing, where `link` characters (`-`, `|`, `/`, `\`) join the names. Every graph method, from `->path()` and `->middle()` to `->arrange()` and `->shapes()`, is in [Graphs](methods/graph.md).
