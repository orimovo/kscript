# Graphs

A graph is a set of nodes and the edges between them: towns and the roads that join them, jobs and the jobs each one waits for, rooms and the doors between them. A node can be any value, such as a name, a number or a `{ row, column }` point, and an edge can carry a value of its own, such as a distance or a whole record.

The quickest way to write one is a ```` ```graph ```` block, one edge a line. `--` is an edge both ways and `->` an edge one way, and what an edge carries goes in brackets after it:

````kscript
$roads = ```graph
  London -- Oxford (57)
  Oxford -- Bath (70)
  London -- Reading (40)
  Reading -- Bath (73)
  ```
echo $roads->nodes()                            // ['London', 'Oxford', 'Bath', 'Reading'] because nodes keep the order they were first written
echo $roads->path(from: 'London', to: 'Bath').cost   // 113 because London to Reading to Bath is 40 + 73
````

A block's edges all go both ways or all go one way, so `--` and `->` aren't mixed in one block. Numbers that aren't quoted are numbers, a word or quoted text is text, and a line with one node and no edge adds the node on its own. `//` starts a comment.

Brackets hold one value, `(57)`, or named values and flags, `(distance: 57, lit)`, which read as a map whose fields the edge gives straight back:

````kscript
$roads = ```graph
  London -- Oxford (distance: 57, lit)
  Oxford -- Bath (distance: 70, not lit)
  ```
$road = $roads->edge(from: 'London', to: 'Oxford')
echo $road.distance   // 57 because the edge's named values are its fields
echo $road.lit        // true because a bare flag is true
````

**Without a block.** A graph is also made from a list, or one node and edge at a time. `[] as graph` and a variable declared as `graph` start an empty one, `->add()` adds a node (with a place, `x:` and `y:`, if you like) and `->connect()` adds an edge, adding its nodes when they are new:

```kscript
$plan: graph = []
$plan->add('Bath', x: 1, y: 0)
$plan->connect('Bath', 'Leeds', 3)
echo $plan->nodes()                   // ['Bath', 'Leeds'] because connect added Leeds
echo $plan->position(of: 'Bath')      // { x: 1, y: 0 } because add placed it there
```

`as graph` reads a list of pairs `[from, to]`, triples `[from, to, value]`, or nodes with the nodes they link to `[node, [others]]`, which is how a puzzle's "5-7,6,2" lines read best:

```kscript
$wires = [[5, [7, 6, 2]], [7, [8]]] as graph
echo $wires->neighbours(of: 5)   // [7, 6, 2] because 5 links to each of them
echo $wires->count()             // 5 because 5, 7, 6, 2 and 8 are the nodes
```

**Typed graphs.** `graph(of: City, edge: Road, directed)` converts each node to `City` and each edge's value to `Road` as they go in, as a typed list does, and `directed` makes the edges go one way:

```kscript
$typed: graph(of: int, edge: int, directed) = [['1', '2', '5']]
echo $typed->nodes()                         // [1, 2] because each node was converted to an int
echo $typed->type()                          // 'graph(of: int, edge: int, directed)'
```

`as` takes the same type, so a list of pairs becomes a one-way graph in one step:

```kscript
$recipe = [['boil', 'tea'], ['tea', 'pour']] as graph(directed)
echo $recipe->order()    // ['boil', 'tea', 'pour'] because each edge says what comes first
```

**Operators.** `in` asks whether a node is in the graph. `+` joins two graphs or adds a list of nodes, and `-` takes a list of nodes away with their edges. `+=` adds one node and `-=` takes one away. `==` is true when two graphs have the same nodes and edges. A `for` loop walks the nodes in the order they were added:

````kscript
$roads = ```graph
  London -- Oxford (57)
  Oxford -- Bath (70)
  ```
echo 'Bath' in $roads                  // true
echo ($roads - ['Oxford'])->count()    // 2 because London and Bath stay, with no road between them
for town in $roads {
  echo $town                           // London, then Oxford, then Bath
}
````

`->add()`, `->connect()`, `->disconnect()` and `->remove()` change the graph they are called on, as setting a map's field changes the map, so `$plan->connect('Bath', 'Leeds')` needs no `$plan =` in front. Each gives the graph back too, so they chain. Give them `new` to leave the graph as it is and get a changed copy instead: `$detour = $plan->connect('Bath', 'York', new)`. Every other method gives a new graph. A new graph shares what it can with the old one, so building a big graph a step at a time stays quick.

**Edges.** An edge has `.from`, `.to` and `.value`, `.weight` when its value is a number, and its value's own fields when it carries a map or a record. In a two-way graph an edge is read from the node you asked about, so `->edges(from: 'Bath')` gives edges whose `.from` is Bath.

**Routes.** A route is a path, with `.nodes`, `.edges`, `.cost` and `.steps` (the number of edges). `->convert(to: json)` writes a graph as `{ directed, nodes, edges }`, which `as graph` reads back, and `->convert(to: mermaid)` and `->convert(to: dot)` draw it.

**Find out about a graph:** [count](#-count) · [is_empty](#-is_empty) · [is_directed](#-is_directed) · [contains](#-contains) · [nodes](#-nodes) · [edges](#-edges) · [edge](#-edge) · [neighbours](#-neighbours)

**Build and change:** [add](#-add) · [connect](#-connect) · [disconnect](#-disconnect) · [remove](#-remove) · [only](#-only) · [reverse](#-reverse)

**Routes:** [path](#-path) · [paths](#-paths) · [distances](#-distances) · [walk](#-walk)

**Shape of the graph:** [groups](#-groups) · [order](#-order) · [cycles](#-cycles) · [tree](#-tree) · [middle](#-middle)

**Pictures:** [arrange](#-arrange) · [position](#-position) · [shapes](#-shapes), and `@graph()`, which makes a graph from a drawing or a grid

## ->add()

`->add(node, x:, y:, new)` adds the node to the graph, with no edges yet. With `x:` and `y:` the node is placed there too, which [`->position()`](#-position) reads back. A node the graph has already stays as it is:

```kscript
$stops: graph = []
$stops->add('Leeds')->add('York', x: 4, y: 2)
echo $stops->nodes()                 // ['Leeds', 'York'] because each add changed $stops
echo $stops->position(of: 'York')    // { x: 4, y: 2 } because add placed York there
echo $stops->add('Leeds')->count()   // 2 because Leeds is in the graph already
echo $stops->add('Hull', new)->count()   // 3 because new added Hull to a copy
echo $stops->count()                 // 2 because new left $stops as it was
```


## ->arrange()

`->arrange(grid)` gives each node a place, when the graph is a grid of rows and columns: each node links to the nodes beside it, up, down, left and right. It works out the rows from the edges alone, so a puzzle that only says which lights are wired together can still find where each light is:

```kscript
// A 3 by 3 grid, numbered 1 to 9 across the rows, given only as wires.
$lights = [[1, [2, 4]], [2, [3, 5]], [3, [6]], [4, [5, 7]], [5, [6, 8]], [6, [9]], [7, [8]], [8, [9]]] as graph
$laid = $lights->arrange(grid)
echo $laid->position(of: 5)   // { x: 1, y: 1 } because 5 is in the middle, one step from each side
```

A grid can be turned or flipped and still have the same edges, so `pin:` says where some nodes go, and the grid is turned, flipped and moved until they're there. Pin three nodes that aren't in a line, so only one way fits:

```kscript
$lights = [[1, [2, 4]], [2, [3, 5]], [3, [6]], [4, [5, 7]], [5, [6, 8]], [6, [9]], [7, [8]], [8, [9]]] as graph
$laid = $lights->arrange(grid, pin: { 1: { x: 10, y: 10 }, 2: { x: 11, y: 10 }, 4: { x: 10, y: 11 } })
echo $laid->position(of: 9)   // { x: 12, y: 12 } because 9 is two steps across and two down from 1
```

`->arrange(Office)` places each node where a [mask](../types.md) draws it instead. The drawing names every node, and its links must be edges of the graph. A graph made with `@graph(Office)` is placed already.


## ->connect()

`->connect(from, to, value, new)` adds an edge from one node to the other, adding either node when it's new. `value` is what the edge carries: a number, text, a map or a record. Connecting two nodes again replaces their edge:

```kscript
$roads: graph = []
$roads->connect('London', 'Oxford', 57)->connect('Oxford', 'Bath', 70)
echo $roads->nodes()                                             // ['London', 'Oxford', 'Bath']
echo $roads->connect('London', 'Oxford', 60)->edge(from: 'London', to: 'Oxford').weight   // 60 because the new edge replaced the old one
$detour = $roads->connect('Bath', 'Bristol', 19, new)
echo $roads->count()                                             // 3 because new left $roads as it was
echo $detour->count()                                            // 4 because the copy has Bristol
```

In a one-way graph, `both` adds the edge back the other way too:

```kscript
$jobs: graph(directed) = []
$jobs->connect('a', 'b', both)
echo $jobs->neighbours(of: 'b')   // ['a'] because both added b -> a as well
```


## ->contains()

`->contains(node)` is true when the node is in the graph. `node in $graph` asks the same. Nodes match with `===`, so `1` and `'1'` are different nodes:

```kscript
$wires = [[1, 2]] as graph
echo $wires->contains(1)     // true
echo $wires->contains('1')   // false because '1' is text and the node is the number 1
```


## ->count()

`->count()` is how many nodes the graph has: the towns on a map, the jobs in a plan, the people in a network. To count the connections instead, count `->edges()`:

````kscript
$roads = ```graph
  London -- Oxford
  Oxford -- Bath
  ```
echo $roads->count()            // 3 because London, Oxford and Bath are the nodes
echo $roads->edges()->count()   // 2 because two lines join them
````


## ->cycles()

`->cycles()` gives every loop in the graph, each once, as a path that ends where it starts. In a two-way graph a loop needs three nodes or more, since going along an edge and straight back isn't a loop. `limit:` stops after that many:

```kscript
$net = [['A', 'B'], ['B', 'C'], ['C', 'A'], ['C', 'D'], ['D', 'A']] as graph
echo $net->cycles()->count()             // 3 because A-B-C, A-C-D and A-B-C-D each go round once
echo $net->cycles()->first().nodes       // ['A', 'B', 'C', 'A']
echo $net->cycles(limit: 1)->count()     // 1
```


## ->disconnect()

`->disconnect(from, to, new)` takes away the edge between the two nodes, as if a road were closed. Both nodes stay in the graph, even if nothing else joins them now, so you can still ask how far apart they are:

```kscript
$wires = [['a', 'b'], ['b', 'c']] as graph
$wires->disconnect('a', 'b')
echo $wires->edges()->count()   // 1 because only the b-c wire is left
echo $wires->count()            // 3 because a stays, with no edges
```


## ->distances()

`->distances(from:)` gives the cheapest cost from one node to each node it can reach, as a map, nearest first. It takes the same `by:`, `where:` and `within:` as [`->path()`](#-path):

````kscript
$roads = ```graph
  London -- Oxford (57)
  Oxford -- Bath (70)
  London -- Reading (40)
  Reading -- Bath (73)
  ```
echo $roads->distances(from: 'London')               // { London: 0, Reading: 40, Oxford: 57, Bath: 113 }
echo $roads->distances(from: 'London', within: 60)   // { London: 0, Reading: 40, Oxford: 57 } because Bath is further than 60
````


## ->edge()

`->edge(from, to)` gives the edge between two nodes, or `null` when there's none. In a two-way graph it doesn't matter which way round you ask, and the edge is read from `from:`'s end:

````kscript
$roads = ```graph
  London -- Oxford (distance: 57, lit)
  ```
$road = $roads->edge(from: 'Oxford', to: 'London')
echo $road.from       // 'Oxford' because the edge is read from the end asked about
echo $road.distance   // 57
echo $roads->edge(from: 'London', to: 'Bath')   // null because there's no such road
````


## ->edges()

`->edges()` gives every edge, in the order they were added. `from:` keeps those leaving a node, `to:` those arriving at one, and `where:` those a function is true for:

````kscript
$roads = ```graph
  London -- Oxford (57)
  Oxford -- Bath (70)
  London -- Reading (40)
  ```
echo $roads->edges()->count()                                         // 3
echo $roads->edges(from: 'London')->map(fn(road) => $road.to)         // ['Oxford', 'Reading']
echo $roads->edges(where: fn(road) => $road.weight > 50)->count()     // 2 because only Reading's road is 50 or less
````


## ->groups()

`->groups()` splits the graph into the groups of nodes that are joined to each other, each a list. In a one-way graph, `strong` gives the groups where every node can reach every other along the arrows:

```kscript
$parts = [['a', 'b'], ['b', 'c'], ['x', 'y']] as graph
echo $parts->groups()   // [['a', 'b', 'c'], ['x', 'y']] because nothing joins x and y to the others
```


## ->is_directed()

`->is_directed()` is true when the graph's edges go one way, as in a list of jobs where one must finish before another starts. A ```` ```graph ```` block of `->` lines is directed, and so is a graph declared `graph(directed)`; `--` lines and a list read `as graph` go both ways:

````kscript
$jobs = ```graph
  install -> test
  ```
echo $jobs->is_directed()                       // true because -> lines go one way
echo ([['a', 'b']] as graph)->is_directed()     // false because a list makes a two-way graph
````


## ->is_empty()

`->is_empty()` is true when the graph has no nodes. A graph built up from nothing starts empty, so this is the check before asking for paths or layouts:

```kscript
$plan: graph = []
echo $plan->is_empty()                 // true because nothing has been added yet
echo $plan->add('Bath')->is_empty()    // false because Bath is a node now
```


## ->middle()

`->middle()` gives the node at the middle of the graph: the one whose farthest node is nearest. Edges cost their number, or what `by:` says, and `where:` keeps only some edges. When several nodes tie, the first added wins, and `all` gives every one of them:

```kscript
// A 3 by 3 grid of lights: 5 is in the middle, two steps at most from any light.
$lights = [[1, [2, 4]], [2, [3, 5]], [3, [6]], [4, [5, 7]], [5, [6, 8]], [6, [9]], [7, [8]], [8, [9]]] as graph
echo $lights->middle()   // 5
```

`measure:` picks what "middle" means. `farthest` (the default) is the nearest farthest node, `total` is the smallest total distance to every node, and `between` is the node the most shortest routes pass through:

````kscript
$roads = ```graph
  Leeds -- York
  Leeds -- Hull
  Leeds -- Bradford
  Bradford -- Halifax
  ```
echo $roads->middle(measure: between)   // 'Leeds' because most routes go through Leeds
echo $roads->middle(all)                // ['Leeds', 'Bradford'] because each is two steps at most from every town
````


## ->neighbours()

`->neighbours(of:)` gives the nodes one edge away from a node, in the order their edges were added. In a one-way graph, `direction:` says which edges count: `outgoing` (the default), `incoming` or `both`. `where:` keeps only the edges a function is true for:

````kscript
$jobs = ```graph
  install -> test
  install -> lint
  test -> deploy
  ```
echo $jobs->neighbours(of: 'install')                         // ['test', 'lint']
echo $jobs->neighbours(of: 'test', direction: incoming)       // ['install'] because install is what test waits for
echo $jobs->neighbours(of: 'test', direction: both)           // ['install', 'deploy']
````


## ->nodes()

`->nodes(where?)` gives the nodes in the order they were first added, so the list reads the way the graph was written. `where:` keeps only the nodes a function is true for, such as the towns over a certain size:

```kscript
$wires = [[1, [2, 3]], [3, [4]]] as graph
echo $wires->nodes()                                 // [1, 2, 3, 4] because that is the order they first appear
echo $wires->nodes(where: fn(light) => $light > 2)   // [3, 4] because only 3 and 4 are above 2
```


## ->only()

`->only(nodes:)` gives a smaller graph with only those nodes and the edges between them, such as one floor of a building or one team in an organisation. Edges that lead out to a node you left out go too:

```kscript
$wires = [['a', 'b'], ['b', 'c'], ['c', 'd']] as graph
$middle = $wires->only(nodes: ['b', 'c'])
echo $middle->nodes()             // ['b', 'c'] because only those were asked for
echo $middle->edges()->count()    // 1 because only the b-c edge has both ends kept
```


## ->order()

`->order()` puts the nodes of a one-way graph in an order where every edge points forward: each job comes after the jobs it waits for. When the arrows go round in a loop there is no such order, and the error names the loop:

````kscript
$jobs = ```graph
  install -> test
  install -> lint
  lint -> deploy
  test -> deploy
  ```
echo $jobs->order()   // ['install', 'test', 'lint', 'deploy'] because deploy waits for both test and lint
````


## ->path()

`->path(from:, to:)` gives the cheapest route between two nodes, or `null` when there's none. Plain number edges cost their number, other edges 1 a step, and `by:` says what an edge costs instead. The route has `.nodes`, `.edges`, `.cost` and `.steps`:

````kscript
$roads = ```graph
  London -- Oxford (distance: 57, lit)
  Oxford -- Bath (distance: 70, lit)
  London -- Reading (distance: 40, not lit)
  Reading -- Bath (distance: 73, lit)
  ```
$route = $roads->path(from: 'London', to: 'Bath', by: .distance)
echo $route.nodes   // ['London', 'Reading', 'Bath'] because 40 + 73 is less than 57 + 70
echo $route.cost    // 113
````

The other options shape the route:

- `fewest` counts steps, whatever the edges hold.
- `longest` gives the most costly route that doesn't repeat a node.
- `where:` keeps only the edges a function is true for, and `avoid:` never passes through those nodes.
- `via:` goes through those nodes, in order, on the way.
- `within:` gives up on routes that cost more.
- `guess:` is a function that guesses the cost left from a node to `to:`. A guess that is never too high finds the same route faster, as A* does.

````kscript
$roads = ```graph
  London -- Oxford (distance: 57, lit)
  Oxford -- Bath (distance: 70, lit)
  London -- Reading (distance: 40, not lit)
  Reading -- Bath (distance: 73, lit)
  ```
echo $roads->path(from: 'London', to: 'Bath', by: .distance, where: .lit).cost      // 127 because the road to Reading isn't lit
echo $roads->path(from: 'London', to: 'Bath', avoid: ['Oxford'], by: .distance).nodes   // ['London', 'Reading', 'Bath']
echo $roads->path(from: 'London', to: 'Bath', by: .distance, within: 100)          // null because every route costs more than 100
````


## ->paths()

`->paths(from:, to:)` gives every route between two nodes that doesn't pass through a node twice, cheapest first. It takes `by:`, `where:`, `avoid:` and `within:` as [`->path()`](#-path) does, and `limit:` stops after that many:

````kscript
$roads = ```graph
  London -- Oxford (57)
  Oxford -- Bath (70)
  London -- Reading (40)
  Reading -- Bath (73)
  ```
$routes = $roads->paths(from: 'London', to: 'Bath')
echo $routes->count()                        // 2
echo $routes->map(fn(route) => $route.cost)   // [113, 127] because the cheapest comes first
````


## ->position()

`->position(of:)` gives where a node was placed, `{ x, y }`, or `null` when it has no place. Nodes are placed by `->add(x:, y:)`, by [`->arrange()`](#-arrange), and by `@graph()`, which puts each node where it's drawn:

```kscript
$plan = ([] as graph)->add('Bath', x: 3, y: 1)->add('Leeds')
echo $plan->position(of: 'Bath')    // { x: 3, y: 1 }
echo $plan->position(of: 'Leeds')   // null because Leeds was added without a place
```


## ->remove()

`->remove(nodes, new)` takes away a node, or each node of a list or set, and every edge that touches them, as if a station closed and took its lines with it. Use [`->disconnect()`](#-disconnect) to take away one edge and keep the nodes:

```kscript
$wires = [['a', 'b'], ['b', 'c'], ['c', 'd']] as graph
$cut = $wires->remove('b', new)
echo $cut->nodes()              // ['a', 'c', 'd'] because b is gone from the copy
echo $cut->edges()->count()     // 1 because only c-d doesn't touch b
$wires->remove(['a', 'd'])
echo $wires->nodes()            // ['b', 'c'] because a list removes each of its nodes
```


## ->reverse()

`->reverse()` gives a one-way graph with every arrow turned round, so what each node waits for becomes what waits for it:

````kscript
$jobs = ```graph
  install -> test
  test -> deploy
  ```
echo $jobs->reverse()->neighbours(of: 'test')   // ['install'] because test -> deploy is now deploy -> test
````


## ->shapes()

`->shapes(Mask)` finds every group of nodes the mask's drawing fits, each once. A drawing names its nodes with letters and joins them with `link` characters: `-` across, `|` down, `/` and `\` on the slant. A letter mapped to `any` stands for any node, and one mapped to a value, a regex or a function for nodes that fit it. Each match is `{ kind, nodes }`, with `nodes` keyed by the drawing's letters:

````kscript
type Triangle extends Mask {
  layout: ```text
      a
     / \
    b---c
    ```
  symbols: { a: any, b: any, c: any, '-': link, '/': link, '\': link }
}

$net = [['A', 'B'], ['B', 'C'], ['C', 'A'], ['C', 'D'], ['D', 'A']] as graph
echo $net->shapes(Triangle)->count()            // 2 because A, B, C and A, C, D each make a triangle
echo $net->shapes(Triangle)->first().nodes      // { a: 'A', b: 'B', c: 'C' }
````

A graph works as the pattern too, without a mask: each of its nodes stands for any node, and its edges must be there. Its matches have `kind: 'graph'`:

````kscript
$net = [['A', 'B'], ['B', 'C'], ['C', 'A'], ['C', 'D'], ['D', 'A']] as graph
$triangle = ```graph
  a -- b
  b -- c
  c -- a
  ```
echo $net->shapes($triangle)->count()   // 2 because it finds the same triangles as the mask
````


## ->tree()

`->tree()` gives the cheapest set of edges that still joins every node of a two-way graph: the cheapest way to wire every town together. Edges cost their number, or what `by:` says, and `largest` keeps the most costly edges instead:

````kscript
$cables = ```graph
  London -- Oxford (57)
  Oxford -- Bath (70)
  London -- Reading (40)
  Reading -- Bath (73)
  ```
$tree = $cables->tree()
echo $tree->edges()->count()                                   // 3 because four towns need three cables
echo $tree->edges()->map(fn(cable) => $cable.weight)->sum()    // 167 because 40 + 57 + 70 is the cheapest
````


## ->walk()

`->walk(from:)` gives every node that can be reached from one node, in the order a search meets them: `breadth` (the default) goes out a step at a time, nearest first, and `depth` follows each route as far as it goes before trying the next. `where:` keeps only some edges, and `until:` stops at the first node a function is true for:

```kscript
$wires = [[1, [2, 3]], [2, [4]], [3, [5]]] as graph
echo $wires->walk(from: 1)                    // [1, 2, 3, 4, 5]
echo $wires->walk(from: 1, order: depth)      // [1, 2, 4, 3, 5] because 2's branch is followed to its end first
echo $wires->walk(from: 1, until: fn(light) => $light == 4)   // [1, 2, 3, 4]
```
