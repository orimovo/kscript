# Graphs

## Introduction

A graph is a set of nodes and the edges between them: towns and the roads that join them, jobs and the jobs each one waits for, rooms and the doors between them, lights and the wires between them. Whenever a question is about how things connect ("what's the quickest way there?", "what has to happen first?", "which of these are joined up?"), a graph answers it in one method call.

A node can be any value: a name, a number, or a `{ row, column }` point. An edge can carry a value of its own, such as a distance or a whole record. Every method a graph has, with more examples, is in [Graph methods](methods/graph.md). This page shows how to use them for the questions people ask most.

```kscript
$roads = [['London', 'Oxford', 57], ['Oxford', 'Bath', 70], ['London', 'Reading', 40], ['Reading', 'Bath', 73]] as graph
echo $roads->path(from: 'London', to: 'Bath').nodes      // ['London', 'Reading', 'Bath'] because 40 + 73 is less than 57 + 70
```

## Writing a graph

The clearest way to write a graph is a ```` ```graph ```` block, one edge a line. `--` is an edge both ways, like a road, and `->` an edge one way, like a job that must come before another. What an edge carries goes in brackets after it:

````kscript
$roads = ```graph
  London -- Oxford (57)
  Oxford -- Bath (70)
  London -- Reading (40)
  Reading -- Bath (73)
  ```
echo $roads->nodes()          // ['London', 'Oxford', 'Bath', 'Reading'] because nodes keep the order they were first written
echo $roads->is_directed()    // false because -- edges go both ways
````

A block's edges all go both ways or all go one way, so `--` and `->` aren't mixed in one block. A number that isn't quoted is a number, and a word or quoted text is text. A line with one node and no edge adds the node on its own, and `//` starts a comment.

### Edges that carry more than a number

Brackets can hold named values and flags instead of one value. The edge then reads as a map, and its names are the edge's own fields:

````kscript
$roads = ```graph
  London -- Oxford (distance: 57, toll)
  Oxford -- Bath (distance: 70, not toll)
  ```
$road = $roads->edge(from: 'London', to: 'Oxford')
echo $road.distance       // 57 because named values are the edge's fields
echo $road.toll           // true because a bare flag is true
````

## Building a graph step by step

When the nodes come from data, such as rows from a database, build the graph a step at a time. A variable declared as `graph` starts empty. `->add()` adds a node, with a place (`x:` and `y:`) if you like, and `->connect()` adds an edge, adding its nodes when they are new:

```kscript
$network: graph = []
$network->connect('Leeds', 'York', 25)
$network->connect('York', 'Hull', 38)
$network->add('Whitby', x: 9, y: 1)
echo $network->nodes()            // ['Leeds', 'York', 'Hull', 'Whitby'] because connect added three towns and add one more
echo $network->edges()->count()   // 2 because Whitby has no road yet
```

`->add()`, `->connect()`, `->disconnect()` and `->remove()` change the graph in the variable they are called on, as setting a map's field changes the map, so there is no `$network =` to write. Like a map, a graph is copied by `=`: after `$plan = $network`, a road added to `$plan` is not on `$network`. Give them `new` to keep the graph as it is and get a changed copy in one step: `$plan = $network->connect('Hull', 'Whitby', new)`. Building a big graph one edge at a time stays quick, and so does copying one, because each change shares what it can with the graph before it.

### Reading a list as a graph

`as graph` turns a list into a graph. Each item is a pair `[from, to]`, a triple `[from, to, value]`, or a node with the nodes it links to, `[node, [others]]`, which is how a puzzle's "5-7,6,2" lines read best:

```kscript
$wires = [[5, [7, 6, 2]], [7, [8]]] as graph
echo $wires->neighbours(of: 5)    // [7, 6, 2] because 5 is wired to each of them
echo $wires->count()              // 5 because 5, 7, 6, 2 and 8 are the nodes
```

### Typed graphs

`graph(of: City, edge: Road, directed)` converts each node and each edge's value as they go in, as a typed list does, and stops with an error for one that doesn't fit. `directed` makes the edges go one way:

```kscript
$steps: graph(of: int, edge: int, directed) = [['1', '2', '5']]
echo $steps->nodes()          // [1, 2] because each node was converted to an int
echo $steps->is_directed()    // true because the type says directed
```

## Asking about a graph

A graph answers questions about itself without a loop. `in` asks whether a node is there, `->neighbours(of:)` gives the nodes one edge away, and `->edges()` gives the edges, which `from:`, `to:` and `where:` narrow:

````kscript
$roads = ```graph
  London -- Oxford (57)
  Oxford -- Bath (70)
  London -- Reading (40)
  ```
echo 'Bath' in $roads                                             // true because Bath is one of the nodes
echo $roads->neighbours(of: 'London')                             // ['Oxford', 'Reading'] because both have a road to London
echo $roads->edges(where: fn(road) => $road.weight > 50)->count()   // 2 because only the road to Reading is 50 or shorter
````

An edge has `.from`, `.to` and `.value`, `.weight` when its value is a number, and its value's fields when it carries a map or a record. In a two-way graph an edge is read from the end you asked about.

## Finding the best route

`->path(from:, to:)` gives the cheapest route between two nodes, or `null` when there is none. Number edges cost their number, other edges cost 1 a step, and `by:` says what an edge costs instead. A route has `.nodes`, `.edges`, `.cost` and `.steps`:

````kscript
$roads = ```graph
  London -- Oxford (distance: 57, toll)
  Oxford -- Bath (distance: 70, not toll)
  London -- Reading (distance: 40, not toll)
  Reading -- Bath (distance: 73, not toll)
  ```
$route = $roads->path(from: 'London', to: 'Bath', by: .distance)
echo $route.nodes     // ['London', 'Reading', 'Bath'] because 40 + 73 is less than 57 + 70
echo $route.steps     // 2 because the route uses two roads
````

### Routes with rules

The rules of a real trip go in the same call. `where:` keeps only the edges a function is true for, `avoid:` never passes through some nodes, `via:` goes through others in order, `within:` gives up on routes that cost more, and `fewest` counts steps instead of cost:

````kscript
$roads = ```graph
  London -- Oxford (distance: 57, toll)
  Oxford -- Bath (distance: 70, not toll)
  London -- Reading (distance: 40, not toll)
  Reading -- Bath (distance: 73, not toll)
  ```
echo $roads->path(from: 'London', to: 'Bath', by: .distance, via: ['Oxford']).cost      // 127 because the route must go through Oxford
echo $roads->path(from: 'London', to: 'Bath', by: .distance, where: fn(road) => not $road.toll).nodes   // ['London', 'Reading', 'Bath'] because the Oxford road has a toll
echo $roads->path(from: 'London', to: 'Bath', by: .distance, within: 100)              // null because every route is longer than 100
````

`longest` gives the most costly route that doesn't repeat a node, and `guess:` takes a function that guesses the cost left to `to:`, which finds the same route faster on big maps, as A* does.

### Every route, and how far everything is

`->paths()` gives every route between two nodes that doesn't pass through a node twice, cheapest first, for when people want a choice. `->distances(from:)` gives the cheapest cost from one node to every node it can reach, nearest first, such as for "what can I reach within an hour?":

````kscript
$roads = ```graph
  London -- Oxford (57)
  Oxford -- Bath (70)
  London -- Reading (40)
  Reading -- Bath (73)
  ```
echo $roads->paths(from: 'London', to: 'Bath')->map(.cost)     // [113, 127] because there are two routes, cheapest first
echo $roads->distances(from: 'London', within: 60)             // { London: 0, Reading: 40, Oxford: 57 } because Bath is more than 60 away
````

## Going through a graph

`->walk(from:)` gives every node that can be reached from one node, in the order a search meets them. `breadth`, the default, goes out a step at a time, nearest first; `depth` follows each branch to its end before the next. `until:` stops at the first node a function is true for, which suits "find the nearest open shop":

```kscript
$rooms = [['hall', ['kitchen', 'stairs']], ['stairs', ['landing']], ['landing', ['bedroom']]] as graph
echo $rooms->walk(from: 'hall')                                       // ['hall', 'kitchen', 'stairs', 'landing', 'bedroom'] because the rooms one door away come first
echo $rooms->walk(from: 'hall', until: fn(room) => $room == 'landing')    // ['hall', 'kitchen', 'stairs', 'landing'] because the walk stopped at the landing
```

## Putting jobs in order

In a one-way graph where each edge means "comes before", `->order()` gives the nodes in an order where every job comes after the jobs it waits for. It is how a build tool or a recipe decides what to do first. When the arrows go round in a loop there is no such order, and the error names the loop:

````kscript
$recipe = ```graph
  boil_water -> make_tea
  warm_pot -> make_tea
  make_tea -> pour
  ```
echo $recipe->order()     // ['boil_water', 'warm_pot', 'make_tea', 'pour'] because make_tea waits for the first two
````

`->reverse()` turns every arrow round, so "what does this wait for?" becomes "what waits for this?".

## Groups and loops

`->groups()` splits a graph into the groups of nodes that are joined to each other, such as the separate islands of a road network. `->cycles()` gives every loop, each once, which finds circular references:

```kscript
$friends = [['Ann', 'Bo'], ['Bo', 'Cy'], ['Cy', 'Ann'], ['Dev', 'Eli']] as graph
echo $friends->groups()                       // [['Ann', 'Bo', 'Cy'], ['Dev', 'Eli']] because nothing joins Dev and Eli to the others
echo $friends->cycles()->first().nodes        // ['Ann', 'Bo', 'Cy', 'Ann'] because the three of them go round in a loop
```

## The cheapest way to join everything

`->tree()` gives the cheapest set of edges that still joins every node of a two-way graph: the cheapest way to lay cable between every town, or to plan a path network. `largest` keeps the most costly edges instead:

````kscript
$cables = ```graph
  London -- Oxford (57)
  Oxford -- Bath (70)
  London -- Reading (40)
  Reading -- Bath (73)
  ```
$plan = $cables->tree()
echo $plan->edges()->count()          // 3 because four towns need three cables
echo $plan->edges()->sum(.weight)     // 167 because 40 + 57 + 70 is the cheapest set
````

## The middle of a graph

`->middle()` gives the node in the middle: by default, the one whose farthest node is nearest, which is where to put a warehouse so no delivery is too long. `measure: between` gives the node the most shortest routes pass through instead, such as the busiest junction, and `all` gives every node that ties:

````kscript
$roads = ```graph
  Leeds -- York
  Leeds -- Hull
  Leeds -- Bradford
  Bradford -- Halifax
  ```
echo $roads->middle(measure: between)     // 'Leeds' because most routes pass through Leeds
echo $roads->middle(all)                  // ['Leeds', 'Bradford'] because each is two steps at most from every town
````

## Graphs from grids

`@graph(grid: $rows, open: '.')` makes a graph of a grid's open cells, each joined to the open cells beside it, so a maze becomes a graph and `->path()` solves it. Nodes are `{ row, column }` points, and `diagonal` joins cells corner to corner too:

````kscript
$maze = ```text
  ..#
  #..
  ```
$floor = @graph(grid: $maze->lines(), open: '.')
$route = $floor->path(from: { row: 0, column: 0 }, to: { row: 1, column: 2 })
echo $route.steps     // 3 because the route goes right, down and right round the walls
````

[Grids](grids.md) has more on reading grids.

## Graphs from drawings

A [mask](shapes.md) can draw a graph: words are nodes, and the `link` characters (`-` across, `|` down, `/` and `\` on the slant) join them. `@graph(Office)` reads the drawing into a graph, with each node placed where it is drawn, which suits floor plans and maps that are easier to draw than to list:

````kscript
type Office extends Mask {
  layout: ```text
    Hall---Kitchen
     |        |
    Study----Garden
    ```

  symbols: { '-': link, '|': link }
}

$office = @graph(Office)
echo $office->neighbours(of: 'Hall')      // ['Kitchen', 'Study'] because Hall is linked across to Kitchen and down to Study
echo $office->position(of: 'Garden')      // { x: 9, y: 2 } because Garden is drawn nine across and two down
````

The other way round, `->shapes(Mask)` finds every group of nodes that a drawing fits, and `->arrange(grid)` works out where each node of a grid-shaped graph goes, from its edges alone. Both are in [Graph methods](methods/graph.md#-shapes).

## Drawing a graph

`->to(type: mermaid)` and `->to(type: dot)` write a graph for a diagram tool, such as a Mermaid block in Markdown or Graphviz. `->convert(to: json)` writes `{ directed, nodes, edges }`, which `as graph` reads back:

```kscript
$jobs: graph(directed) = [['install', 'test'], ['test', 'deploy']]
echo $jobs->to(type: mermaid)->lines()->first()       // 'graph LR' because mermaid starts with the direction it draws in
```

## Operators

`+` joins two graphs, or adds a list of nodes, and `-` takes a list of nodes away with their edges. `+=` adds one node and `-=` takes one away. `==` is true when two graphs have the same nodes and edges, and a `for` loop walks the nodes in the order they were added:

```kscript
$roads = [['London', 'Oxford'], ['Oxford', 'Bath']] as graph
echo ($roads - ['Oxford'])->edges()->count()      // 0 because removing Oxford takes both its roads with it
$roads += 'Hull'
echo $roads->count()                              // 4 because Hull was added without roads
```
