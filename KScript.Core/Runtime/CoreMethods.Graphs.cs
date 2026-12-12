using KScript.Metadata;
using KScript.Syntax.Markup;
using KScript.Syntax.Text;

namespace KScript.Runtime
{
    public sealed partial class CorePackage
    {
        private static GraphValue Graph(object target) => (GraphValue)Values.Unwrap(target);

        /// <summary>
        /// What one edge costs on a route: by: fn(edge) when given, 1 a step with fewest, else a plain number edge's
        /// weight, else 1. Each edge is asked once per search.
        /// </summary>
        private sealed class Costs
        {
            private readonly CallContext call;
            private readonly ICallable by;
            private readonly bool steps;
            private readonly ICallable where;
            private readonly Dictionary<GraphEdge, double> known = new Dictionary<GraphEdge, double>(ReferenceEqualityComparer.Instance);
            private readonly Dictionary<GraphEdge, bool> kept = new Dictionary<GraphEdge, bool>(ReferenceEqualityComparer.Instance);

            public Costs(CallContext call, ICallable by, bool steps, ICallable where)
            {
                this.call = call;
                this.by = by;
                this.steps = steps;
                this.where = where;
            }

            public bool CountsSteps => steps;

            public double Of(GraphEdge edge)
            {
                if (steps) return 1;
                if (known.TryGetValue(edge, out double cost)) return cost;
                if (by != null)
                {
                    object given = call.Call(by, edge);
                    if (!Values.TryNumber(Values.Unwrap(given), out cost))
                        throw call.Error($"by: gives what an edge costs, so it must be a number, but for {edge.ToText()} it gave {Values.Describe(given)}.", ErrorTypes.Type);
                }
                else cost = edge.Weight ?? 1;
                return known[edge] = cost;
            }

            public bool Keeps(GraphEdge edge)
            {
                if (where == null) return true;
                if (kept.TryGetValue(edge, out bool keep)) return keep;
                return kept[edge] = Values.Truthy(call.Call(where, edge));
            }
        }

        /// <summary>A node given to a graph method, as its number in the graph, or an error that names the nodes it has.</summary>
        private static int NodeIndex(CallContext c, GraphValue graph, object node, string argument)
        {
            int i = graph.Index.IndexOf(node);
            if (i >= 0) return i;
            string closest = Spelling.Closest(Values.ToStr(node), graph.Nodes.Select(Values.ToStr));
            throw c.Error($"{argument}: {GraphEdge.NodeText(node)} isn't a node of this graph." + (closest != null ? $" Did you mean {closest}?" : graph.NodeCount <= 12 ? $" It has {string.Join(", ", graph.Nodes.Select(GraphEdge.NodeText))}." : string.Empty), ErrorTypes.Argument);
        }

        private static ICallable OptionalFn(CallContext c, int i, string name) =>
            c.Has(i, name) && c.Arg(i, name) != null ? Values.Unwrap(c.Arg(i, name)) as ICallable ?? throw c.Error($"{name}: takes a function, such as {name}: .distance or {name}: fn(edge) => $edge.distance, but got {Values.Describe(c.Arg(i, name))}.", ErrorTypes.Argument) : null;

        private static List<object> OptionalList(CallContext c, int i, string name)
        {
            if (!c.Has(i, name) || c.Arg(i, name) == null) return null;
            object value = Values.Unwrap(c.Arg(i, name));
            return value as List<object> ?? (value is SetValue set ? set.ToList() : new List<object> { value });
        }

        /// <summary>
        /// The cheapest way from <paramref name="start"/> to every node it reaches: each node's cost and the edge it was
        /// reached by. Dijkstra, or A* with a guess, or Bellman-Ford when an edge costs less than nothing.
        /// </summary>
        private sealed class Reach
        {
            public double[] Cost;
            public int[] Previous;
            public GraphEdge[] By;

            public bool Reached(int node) => !double.IsPositiveInfinity(Cost[node]);

            public GraphPath PathTo(GraphValue.Indexed g, int start, int end)
            {
                if (!Reached(end)) return null;
                var nodes = new List<object>();
                var edges = new List<GraphEdge>();
                for (int at = end; ; at = Previous[at])
                {
                    nodes.Add(g.Nodes[at]);
                    if (at == start) break;
                    edges.Add(By[at]);
                }
                nodes.Reverse();
                edges.Reverse();
                return new GraphPath(nodes, edges, Cost[end]);
            }
        }

        private static Reach Search(CallContext c, GraphValue.Indexed g, int start, Costs costs, bool[] avoided, int target = -1, ICallable guess = null)
        {
            int n = g.Count;
            var reach = new Reach { Cost = Enumerable.Repeat(double.PositiveInfinity, n).ToArray(), Previous = Enumerable.Repeat(-1, n).ToArray(), By = new GraphEdge[n] };
            reach.Cost[start] = 0;
            bool negative = false;
            if (!costs.CountsSteps)
                for (int a = 0; a < n && !negative; a++)
                    foreach (var e in g.Out[a])
                        if (costs.Keeps(e.Edge) && costs.Of(e.Edge) < 0) { negative = true; break; }

            if (negative)
            {
                return SearchNegativeEdges(c, g, costs, avoided, guess, reach, n);
            }

            double?[] guessed = guess == null ? null : new double?[n];
            double Guess(int node)
            {
                if (guessed == null) return 0;
                if (guessed[node] is double known) return known;
                object value = c.Call(guess, g.Nodes[node]);
                if (!Values.TryNumber(Values.Unwrap(value), out double h))
                    throw c.Error($"guess: gives a lower guess of the cost left from a node, so it must be a number, but for {GraphEdge.NodeText(g.Nodes[node])} it gave {Values.Describe(value)}.", ErrorTypes.Type);
                return (guessed[node] = h).Value;
            }

            var queue = new PriorityQueue<int, (double Cost, long Order)>();
            var done = new bool[n];
            long order = 0;
            queue.Enqueue(start, (Guess(start), order++));
            while (queue.TryDequeue(out int a, out _))
            {
                if (done[a]) continue;
                done[a] = true;
                if (a == target) break;
                foreach (var e in g.Out[a])
                {
                    if (done[e.To] || (avoided != null && avoided[e.To]) || !costs.Keeps(e.Edge)) continue;
                    double through = reach.Cost[a] + costs.Of(e.Edge);
                    if (through >= reach.Cost[e.To]) continue;
                    reach.Cost[e.To] = through;
                    reach.Previous[e.To] = a;
                    reach.By[e.To] = e.Edge;
                    queue.Enqueue(e.To, (through + Guess(e.To), order++));
                }
            }
            return reach;
        }

        private static Reach SearchNegativeEdges(CallContext c, GraphValue.Indexed g, Costs costs, bool[] avoided, ICallable guess, Reach reach, int n)
        {
            if (guess != null) throw c.Error("guess: needs every edge to cost 0 or more, and an edge here costs less than nothing.", ErrorTypes.Argument);
            for (int round = 0; round < n; round++)
            {
                bool changed = false;
                for (int a = 0; a < n; a++)
                {
                    if (!reach.Reached(a) || (avoided != null && avoided[a])) continue;
                    foreach (var e in g.Out[a])
                    {
                        if ((avoided != null && avoided[e.To]) || !costs.Keeps(e.Edge)) continue;
                        double through = reach.Cost[a] + costs.Of(e.Edge);
                        if (through >= reach.Cost[e.To]) continue;
                        if (round == n - 1)
                            throw c.Error($"These edges go round in a loop that costs less than nothing each time, so there is no cheapest route: through {GraphEdge.NodeText(g.Nodes[a])} and {GraphEdge.NodeText(g.Nodes[e.To])}.", ErrorTypes.Value);
                        reach.Cost[e.To] = through;
                        reach.Previous[e.To] = a;
                        reach.By[e.To] = e.Edge;
                        changed = true;
                    }
                }
                if (!changed) break;
            }
            return reach;
        }

        /// <summary>The nodes in an order where every edge points forward, or null with a cycle when there is none.</summary>
        private static List<int> Ordered(GraphValue.Indexed g, Costs costs, out List<int> cycle)
        {
            cycle = null;
            int n = g.Count;
            var waiting = new int[n];
            for (int a = 0; a < n; a++)
                foreach (var e in g.Out[a])
                    if (costs.Keeps(e.Edge)) waiting[e.To]++;
            var ready = new SortedSet<int>(Enumerable.Range(0, n).Where(i => waiting[i] == 0));
            var order = new List<int>();
            while (ready.Count > 0)
            {
                int a = ready.Min;
                ready.Remove(a);
                order.Add(a);
                foreach (var e in g.Out[a])
                    if (costs.Keeps(e.Edge) && --waiting[e.To] == 0) ready.Add(e.To);
            }
            if (order.Count == n) return order;
            // A node still waiting is on a cycle or after one: walk back along waiting nodes until one repeats.
            var left = Enumerable.Range(0, n).Where(i => waiting[i] > 0).ToHashSet();
            int at = left.Min();
            var seen = new List<int>();
            while (!seen.Contains(at))
            {
                seen.Add(at);
                at = g.In[at].First(e => left.Contains(e.To) && costs.Keeps(e.Edge)).To;
            }
            cycle = seen.Skip(seen.IndexOf(at)).Reverse().ToList();
            cycle.Add(cycle[0]);
            return null;
        }

        private static string CycleText(GraphValue.Indexed g, List<int> cycle) => string.Join(" -> ", cycle.Select(i => GraphEdge.NodeText(g.Nodes[i])));

        /// <summary>What a changing method gives: the graph itself, now holding <paramref name="next"/>, or with <c>new</c> the copy alone.</summary>
        private static GraphValue Changed(GraphValue graph, GraphValue next, bool copy) => copy ? next : graph.Become(next);

        private static void RegisterGraphMethods(PackageBuilder p)
        {
            RegisterGraphNodes(p);
            RegisterGraphEdges(p);
            RegisterGraphRoutes(p);
            RegisterGraphWalk(p);
            RegisterGraphAnalysis(p);
            RegisterGraphLayoutMethods(p);
            RegisterGraphFields(p);
        }

        private static void RegisterGraphNodes(PackageBuilder p)
        {
            string g = KType.Graph;
            p.Method(g, "count", "", "How many nodes the graph has. ->edges()->count() counts its edges.", KType.Number, (t, c) => (double)Graph(t).NodeCount);
            p.Method(g, "is_empty", "", "True when the graph has no nodes.", KType.Bool, (t, c) => Graph(t).NodeCount == 0);
            p.Method(g, "is_directed", "", "True when the graph's edges go one way: a ```graph block of -> lines, or graph(directed).", KType.Bool, (t, c) => Graph(t).Directed);
            p.Method(g, "contains", "node", "True when the node is in the graph, matched with ===. node in $graph asks the same.", KType.Bool, (t, c) => Graph(t).Contains(c.Arg(0)));
            p.Method(g, "nodes", "where?: fn(node)", "The nodes, in the order they were added, or only those where: is true for.", KType.List, (t, c) =>
            {
                ICallable where = OptionalFn(c, 0, "where");
                return Graph(t).Nodes.Where(n => where == null || Values.Truthy(c.Call(where, n))).ToList();
            });
            // ->add(), ->connect(), ->disconnect() and ->remove() change the graph, as setting a map's field changes the map:
            // $routes->connect('Bath', 'Bristol') needs no $routes = in front. With new, the graph is left as it was and
            // the changed copy given back.
            p.Method(g, "add", "node, x?: number, y?: number, new?: bool", "Adds the node, with no edges yet. With x: and y:, the node is placed there, as ->position(of:) reads. A node already in the graph stays where it is. Changes the graph; with new, gives a changed copy and leaves the graph as it was.", g, (t, c) =>
            {
                GraphValue graph = Graph(t);
                object node = c.Need(0);
                if (c.Has(1, "x") != c.Has(2, "y")) throw c.Error("A place needs both x: and y:, such as ->add('Bath', x: 1, y: 0).", ErrorTypes.Argument);
                return Changed(graph, c.Has(1, "x") ? graph.Place(node, new GraphValue.Position(c.Num(1), c.Num(2))) : graph.Add(node), c.Bool(3));
            });
            p.Method(g, "connect", "from, to, value?: any, both?: bool, new?: bool", "Adds an edge from one node to the other, adding either node when it is new. value is what the edge carries: a number, or a record such as Road(distance: 57, lit). In a one-way graph, both adds the edge back too. Connecting two nodes again replaces their edge. Changes the graph; with new, gives a changed copy and leaves the graph as it was.", g, (t, c) =>
            {
                GraphValue graph = Graph(t);
                object value = c.Has(2, "value") ? c.Arg(2, "value") : null;
                GraphValue result = graph.Connect(c.Need(0), c.Need(1), value);
                if (c.Bool(3))
                {
                    if (!graph.Directed) throw c.Error("both is for a one-way graph. Every edge of this graph goes both ways already.", ErrorTypes.Argument);
                    result = result.Connect(c.Need(1), c.Need(0), value);
                }
                return Changed(graph, result, c.Bool(4));
            });
            p.Method(g, "disconnect", "from, to, new?: bool", "Takes away the edge between the two nodes. Both nodes stay. Changes the graph; with new, gives a changed copy and leaves the graph as it was.", g, (t, c) =>
                Changed(Graph(t), Graph(t).Disconnect(c.Need(0), c.Need(1)), c.Bool(2)));
            p.Method(g, "remove", "nodes, new?: bool", "Takes away the node, or each node of a list or set, and every edge that touches them, as $graph - nodes does. Changes the graph; with new, gives a changed copy and leaves the graph as it was.", g, (t, c) =>
                Changed(Graph(t), Graph(t).RemoveAll(Values.Unwrap(c.Need(0)) is List<object> or SetValue ? SetValue.ItemsOf(c.Need(0)) : new[] { c.Need(0) }), c.Bool(1)));
        }

        private static void RegisterGraphEdges(PackageBuilder p)
        {
            string g = KType.Graph;
            p.Method(g, "neighbours", "of, direction?: outgoing|incoming|both, where?: fn(edge)", "The nodes one edge away from of:, in the order their edges were added. In a one-way graph, direction: says which edges count: outgoing (the default), incoming or both. where: keeps only the edges it is true for.", KType.List, (t, c) =>
            {
                GraphValue graph = Graph(t);
                NodeIndex(c, graph, c.Arg(0, "of"), "of");
                string direction = c.Has(1, "direction") ? Values.ToStr(c.Arg(1, "direction")) : "outgoing";
                ICallable where = OptionalFn(c, 2, "where");
                var found = new List<object>();
                var seen = new HashSet<object>(SetValue.ItemComparer.Instance);
                object of = Values.Unwrap(c.Arg(0, "of"));
                foreach (GraphEdge edge in graph.EdgesAt(of, direction))
                {
                    // An incoming edge arrives at of:, so the neighbour is where it comes from.
                    object other = SetValue.ItemComparer.Instance.Equals(edge.To, of) ? edge.From : edge.To;
                    if ((where == null || Values.Truthy(c.Call(where, edge))) && seen.Add(GraphValue.Key(other))) found.Add(other);
                }
                return found;
            });
            p.Method(g, "edges", "from?: any, to?: any, where?: fn(edge)", "The edges, in the order they were added: those leaving from:, arriving at to:, or between the two, and only those where: is true for. Each has .from, .to and its value's fields.", KType.List, (t, c) =>
            {
                GraphValue graph = Graph(t);
                bool hasFrom = c.Has(0, "from"), hasTo = c.Has(1, "to");
                ICallable where = OptionalFn(c, 2, "where");
                IEnumerable<GraphEdge> edges;
                if (hasFrom)
                {
                    NodeIndex(c, graph, c.Arg(0, "from"), "from");
                    edges = graph.EdgesAt(c.Arg(0, "from"));
                    if (hasTo) edges = edges.Where(e => SetValue.ItemComparer.Instance.Equals(e.To, c.Arg(1, "to")));
                }
                else if (hasTo)
                {
                    NodeIndex(c, graph, c.Arg(1, "to"), "to");
                    edges = graph.EdgesAt(c.Arg(1, "to"), "incoming");
                }
                else edges = graph.Edges;
                return edges.Where(e => where == null || Values.Truthy(c.Call(where, e))).Cast<object>().ToList();
            });
            p.Method(g, "edge", "from, to", "The edge from one node to the other (either way round in a two-way graph), or null when there is none.", KType.GraphEdge, (t, c) => Graph(t).Edge(c.Need(0), c.Need(1)));
        }

        private static void RegisterGraphRoutes(PackageBuilder p)
        {
            string g = KType.Graph;
            const string routeHelp = "by: is what an edge costs (.distance, or fn(edge) => ...); plain number edges cost their number, and anything else costs 1 a step. fewest counts steps whatever the edges hold. where: keeps only the edges it is true for, avoid: never passes through those nodes";
            p.Method(g, "path", "from, to, by?: fn(edge), fewest?: bool, longest?: bool, where?: fn(edge), avoid?: list, via?: list, within?: number, guess?: fn(node)",
                "The best route from one node to another, or null when there is none. " + routeHelp + ", via: passes through those nodes in order, and within: gives null when the best route costs more. longest finds the most costly route instead, in a one-way graph with no cycles (a project's critical path). guess: is a lower guess of the cost left from a node, which makes searches of big graphs such as grids faster without changing the answer. The route has .nodes, .edges, .cost and .steps.",
                KType.GraphPath, (t, c) => Route(c, Graph(t)));
            p.Method(g, "paths", "from, to, by?: fn(edge), where?: fn(edge), avoid?: list, within?: number, limit?: number",
                "Every route from one node to another that never visits a node twice, cheapest first. " + routeHelp + ", within: keeps the routes that cost no more, and limit: how many to give.",
                KType.List, (t, c) => Routes(c, Graph(t)));
            p.Method(g, "distances", "from, by?: fn(edge), where?: fn(edge), within?: number",
                "A map from each node that from: reaches to what its best route costs, nearest first: one search instead of a ->path() for each. by: and where: work as for ->path(), and within: leaves out the nodes that cost more.",
                KType.Map, (t, c) =>
                {
                    GraphValue graph = Graph(t);
                    GraphValue.Indexed gi = graph.Index;
                    int start = NodeIndex(c, graph, c.Arg(0, "from"), "from");
                    Reach reach = Search(c, gi, start, new Costs(c, OptionalFn(c, 1, "by"), false, OptionalFn(c, 2, "where")), null);
                    double within = c.Has(3, "within") ? c.Num(3) : double.PositiveInfinity;
                    var result = new ScriptMap(StringComparer.Ordinal);
                    // Nearest first; nodes the same distance away keep the order they were added in.
                    foreach (int i in Enumerable.Range(0, gi.Count).Where(i => reach.Reached(i) && reach.Cost[i] <= within).OrderBy(i => reach.Cost[i]))
                        result[Values.ToStr(gi.Nodes[i])] = reach.Cost[i];
                    return result;
                });
        }

        private static void RegisterGraphWalk(PackageBuilder p)
        {
            string g = KType.Graph;
            p.Method(g, "walk", "from, order?: breadth|depth, where?: fn(edge), until?: fn(node)",
                "Every node from: reaches, in the order a search meets them: order: breadth (the default) gives the nearest first, and depth follows each way to its end before turning back. where: keeps only the edges it is true for, and until: stops at the first node it is true for, which is the last one given.",
                KType.List, (t, c) =>
                {
                    GraphValue graph = Graph(t);
                    GraphValue.Indexed gi = graph.Index;
                    int start = NodeIndex(c, graph, c.Arg(0, "from"), "from");
                    bool depth = c.Has(1, "order") && Values.ToStr(c.Arg(1, "order")) == "depth";
                    var costs = new Costs(c, null, true, OptionalFn(c, 2, "where"));
                    ICallable until = OptionalFn(c, 3, "until");
                    var seen = new bool[gi.Count];
                    var found = new List<object>();
                    bool Visit(int node)
                    {
                        found.Add(gi.Nodes[node]);
                        return until != null && Values.Truthy(c.Call(until, gi.Nodes[node]));
                    }
                    if (depth)
                    {
                        bool Deep(int node)
                        {
                            seen[node] = true;
                            if (Visit(node)) return true;
                            foreach (var e in gi.Out[node])
                                if (!seen[e.To] && costs.Keeps(e.Edge) && Deep(e.To)) return true;
                            return false;
                        }
                        Deep(start);
                        return found;
                    }
                    var queue = new Queue<int>();
                    queue.Enqueue(start);
                    seen[start] = true;
                    while (queue.Count > 0)
                    {
                        int node = queue.Dequeue();
                        if (Visit(node)) break;
                        foreach (var e in gi.Out[node])
                            if (!seen[e.To] && costs.Keeps(e.Edge))
                            {
                                seen[e.To] = true;
                                queue.Enqueue(e.To);
                            }
                    }
                    return found;
                });
        }

        private static void RegisterGraphAnalysis(PackageBuilder p)
        {
            string g = KType.Graph;
            p.Method(g, "groups", "strong?: bool",
                "The separate pieces of the graph, each a list of its nodes, in the order they were added. In a one-way graph, edges count either way, unless strong asks for pieces in which every node can reach every other.",
                KType.List, (t, c) => Groups(Graph(t), c.Bool(0)).Select(group => (object)group).ToList());
            p.Method(g, "order", "",
                "The nodes of a one-way graph in an order where every edge points forward: each node after every node with an edge to it (a topological order). Nodes that could go either way keep the order they were added in. A cycle is an error that shows it.",
                KType.List, (t, c) =>
                {
                    GraphValue graph = Graph(t);
                    if (!graph.Directed) throw c.Error("->order() puts a one-way graph's nodes in order, and every edge of this graph goes both ways. Make it one-way with -> lines, or graph(directed).", ErrorTypes.Value);
                    GraphValue.Indexed gi = graph.Index;
                    List<int> order = Ordered(gi, new Costs(c, null, true, null), out List<int> cycle);
                    if (order == null) throw c.Error($"These nodes need each other, so they have no order: {CycleText(gi, cycle)}.", ErrorTypes.Value);
                    return order.Select(i => gi.Nodes[i]).ToList();
                });
            p.Method(g, "cycles", "limit?: number",
                "Every loop in the graph, each a route that ends where it starts, as ->path() gives. An empty list means the graph has none. limit: stops after that many.",
                KType.List, (t, c) => Cycles(c, Graph(t), c.Has(0, "limit") ? c.Int(0) : int.MaxValue));
            p.Method(g, "tree", "by?: fn(edge), largest?: bool",
                "The cheapest set of edges that still joins every node of a two-way graph (a minimum spanning tree), as a new graph. by: is what an edge costs, as for ->path(). largest keeps the most costly instead. A graph in separate pieces gives a tree for each.",
                g, (t, c) => Tree(c, Graph(t), OptionalFn(c, 0, "by"), c.Bool(1)));
            p.Method(g, "middle", "by?: fn(edge), where?: fn(edge), measure?: farthest|total|between, all?: bool",
                "The node in the middle of the graph. measure: farthest (the default) is the node whose farthest node is nearest; total, the node whose costs to every node add up to the least; between, the node the most best routes between other nodes pass through. by: and where: work as for ->path(). Ties go to the node added first, and all gives every tied node as a list.",
                KType.Any, (t, c) => Middle(c, Graph(t)));
        }

        private static void RegisterGraphLayoutMethods(PackageBuilder p)
        {
            string g = KType.Graph;
            p.Method(g, "reverse", "", "A new graph with every one-way edge turned round. A two-way graph is given back as it is.", g, (t, c) =>
            {
                GraphValue graph = Graph(t);
                if (!graph.Directed) return graph;
                GraphValue result = GraphValue.Of(true, graph.NodeType, graph.EdgeType).AddAll(graph.Nodes);
                foreach (GraphEdge edge in graph.Edges) result = result.Connect(edge.To, edge.From, edge.Value);
                return result;
            });
            p.Method(g, "only", "nodes: list", "A new graph with only these nodes and the edges between them.", g, (t, c) =>
            {
                GraphValue graph = Graph(t);
                SetValue keep = SetValue.Of(OptionalList(c, 0, "nodes") ?? new List<object>());
                return graph.RemoveAll(graph.Nodes.Where(n => !keep.Contains(n)).ToList());
            });
            p.Method(g, "arrange", "mask?: any, grid?: bool, pin?: map",
                "A new graph whose nodes each have a place { x, y }, which ->position(of:) reads. grid unfolds a graph whose nodes link up, down, left and right into rows and columns; a mask (a type that extends Mask) puts each node where its name is drawn. pin: names nodes and where they must go: the shape is turned and flipped until every pin fits, then moved into place.",
                g, (t, c) => GraphLayout.Arrange(c, Graph(t)));
            p.Method(g, "position", "of", "Where a node was placed, as { x, y }: by ->arrange(), ->add(x:, y:), a drawing or a grid. Null for a node that has no place.", KType.Map, (t, c) =>
            {
                GraphValue graph = Graph(t);
                NodeIndex(c, graph, c.Arg(0, "of"), "of");
                return graph.PositionOf(c.Arg(0, "of"))?.ToValue();
            });
            p.Method(g, "shapes", "mask: any",
                "Every place a mask's drawing fits the graph. A character the mask's symbols name stands for a node (any, a value, a regex or a fn(node)); any other word is that exact node; and a link symbol (- | / \\) says the nodes at its ends must be joined by an edge. Each group of nodes matches once, as { kind, nodes }, with nodes a map from each drawn name to the node it matched. A graph works as the pattern too: each of its nodes stands for any node, and its edges must be there.",
                KType.List, (t, c) => GraphLayout.Shapes(c, Graph(t), c.Need(0)));
        }

        private static void RegisterGraphFields(PackageBuilder p)
        {
            p.Field(KType.GraphPath, "nodes", KType.List, "The nodes the route passes through, first to last.");
            p.Field(KType.GraphPath, "edges", KType.List, "The edges the route takes, in order.");
            p.Field(KType.GraphPath, "cost", KType.Number, "What the route costs: its edges' costs added up, or its steps when nothing else is counted.");
            p.Field(KType.GraphPath, "steps", KType.Number, "How many edges the route takes.");
            p.Field(KType.GraphEdge, "from", KType.Any, "The node the edge leaves from (in a two-way graph, the end it was read from).");
            p.Field(KType.GraphEdge, "to", KType.Any, "The node the edge leads to.");
            p.Field(KType.GraphEdge, "value", KType.Any, "What the edge carries: a number, a record such as a Road, or null. Its fields read straight through the edge too: $edge.distance.");
            p.Field(KType.GraphEdge, "weight", KType.Number, "The edge's number, when it carries a plain number.");

            p.Command("graph", "mask?: any, grid?: list, open?: any, diagonal?: bool, by?: fn(from, to)",
                "Makes a graph from a picture. @graph(Office) reads a mask's drawing: each word is a node, placed where it is drawn, and each link symbol (- | / \\) joins the nodes at its ends. @graph(grid: $rows, open: ['.']) joins every open cell of a grid to its open neighbours up, down, left and right (diagonal adds the corners); each node is { row, column }, placed at x: column, y: row, and by: fn(from, to) gives each move its cost.",
                KType.Graph, c => GraphLayout.Make(c));

            p.Examples(
                ("graph->count", "(```graph\n  London -- Oxford\n  Oxford -- Bristol\n```)->count()"),
                ("graph->is_empty", "([] as graph)->is_empty()"),
                ("graph->is_directed", "(```graph\n  install -> test\n```)->is_directed()"),
                ("graph->contains", "(```graph\n  London -- Oxford\n```)->contains('Oxford')"),
                ("graph->nodes", "(```graph\n  London -- Oxford\n  Oxford -- Bristol\n```)->nodes()"),
                ("graph->add", "([] as graph)->add('Bath', x: 1, y: 0)->position(of: 'Bath')"),
                ("graph->connect", "([] as graph)->connect('Bath', 'Bristol', 13)->edge(from: 'Bristol', to: 'Bath').weight"),
                ("graph->disconnect", "(```graph\n  London -- Oxford\n```)->disconnect('London', 'Oxford')->edges()->count()"),
                ("graph->remove", "(```graph\n  London -- Oxford\n  Oxford -- Bristol\n```)->remove('Oxford')->edges()->count()"),
                ("graph->neighbours", "(```graph\n  London -- Oxford\n  Oxford -- Bristol\n```)->neighbours(of: 'Oxford')"),
                ("graph->edges", "(```graph\n  London -- Oxford (57)\n  Oxford -- Bristol (74)\n```)->edges(from: 'Oxford')->map(.to)"),
                ("graph->edge", "(```graph\n  London -- Oxford (57)\n```)->edge(from: 'Oxford', to: 'London')"),
                ("graph->path", "(```graph\n  London -- Oxford (57)\n  Oxford -- Bristol (74)\n  London -- Bristol (200)\n```)->path(from: 'London', to: 'Bristol')"),
                ("graph->paths", "(```graph\n  London -- Oxford (57)\n  Oxford -- Bristol (74)\n  London -- Bristol (200)\n```)->paths(from: 'London', to: 'Bristol')->count()"),
                ("graph->distances", "(```graph\n  London -- Oxford (57)\n  Oxford -- Bristol (74)\n```)->distances(from: 'London')"),
                ("graph->walk", "(```graph\n  install -> compile\n  compile -> test\n  compile -> package\n```)->walk(from: 'install')"),
                ("graph->groups", "(```graph\n  Ada -- Grace\n  Linus -- Ken\n```)->groups()"),
                ("graph->order", "(```graph\n  test -> release\n  install -> test\n```)->order()"),
                ("graph->cycles", "(```graph\n  a -> b\n  b -> a\n```)->cycles()->count()"),
                ("graph->tree", "(```graph\n  London -- Oxford (57)\n  Oxford -- Bristol (74)\n  London -- Bristol (200)\n```)->tree()->edges()->count()"),
                ("graph->middle", "(```graph\n  Leeds -- Sheffield\n  Sheffield -- Nottingham\n  Nottingham -- Leicester\n```)->middle(all)"),
                ("graph->reverse", "(```graph\n  install -> test\n```)->reverse()->neighbours(of: 'test')"),
                ("graph->only", "(```graph\n  London -- Oxford\n  Oxford -- Bristol\n```)->only(['London', 'Oxford'])->edges()->count()"),
                ("graph->arrange", "(```graph\n  a -- b\n  b -- d\n  d -- c\n  c -- a\n```)->arrange(grid, pin: { a: { x: 0, y: 0 }, b: { x: 1, y: 0 }, c: { x: 0, y: 1 } })->position(of: 'd')"),
                ("graph->shapes", "([['A', 'B'], ['B', 'C'], ['C', 'A'], ['C', 'D']] as graph)->shapes(```graph\n  a -- b\n  b -- c\n  c -- a\n```)->count()"),
                ("graph->position", "([] as graph)->add('Bath', x: 3, y: 4)->position(of: 'Bath')"),
                ("@graph", "@graph(grid: ['#..', '...']->map(fn(row) => $row->chars()), open: '.')->count()"));
        }

        /// <summary>->path(): the best route, by the search the options call for.</summary>
        private static GraphPath Route(CallContext c, GraphValue graph)
        {
            GraphValue.Indexed g = graph.Index;
            int start = NodeIndex(c, graph, c.Arg(0, "from"), "from"), end = NodeIndex(c, graph, c.Arg(1, "to"), "to");
            ICallable by = OptionalFn(c, 2, "by");
            bool fewest = c.Bool(3), longest = c.Bool(4);
            if (fewest && by != null) throw c.Error("fewest counts steps, so it leaves by: nothing to do. Use one or the other.", ErrorTypes.Argument);
            if (fewest && longest) throw c.Error("fewest and longest ask for opposite routes. Use one.", ErrorTypes.Argument);
            var costs = new Costs(c, by, fewest, OptionalFn(c, 5, "where"));
            bool[] avoided = null;
            if (OptionalList(c, 6, "avoid") is List<object> avoid)
            {
                avoided = new bool[g.Count];
                foreach (object node in avoid)
                {
                    int i = NodeIndex(c, graph, node, "avoid");
                    if (i == start || i == end) throw c.Error($"avoid: can't hold {GraphEdge.NodeText(node)}, because the route starts or ends there.", ErrorTypes.Argument);
                    avoided[i] = true;
                }
            }
            List<int> stops = new List<int> { start };
            if (OptionalList(c, 7, "via") is List<object> via) stops.AddRange(via.Select(node => NodeIndex(c, graph, node, "via")));
            stops.Add(end);
            double within = c.Has(8, "within") ? c.Num(8) : double.PositiveInfinity;
            ICallable guess = OptionalFn(c, 9, "guess");

            GraphPath found;
            if (longest)
            {
                if (!graph.Directed) throw c.Error("longest needs a one-way graph: in a two-way graph any route can go back and forth for ever. Make it one-way with -> lines, or graph(directed).", ErrorTypes.Value);
                if (guess != null) throw c.Error("guess: speeds up a search for the cheapest route, so it doesn't go with longest.", ErrorTypes.Argument);
                found = null;
                for (int s = 0; s + 1 < stops.Count; s++)
                {
                    GraphPath leg = Longest(c, g, stops[s], stops[s + 1], costs, avoided);
                    if (leg == null) return null;
                    found = found == null ? leg : Join(found, leg);
                }
            }
            else
            {
                found = null;
                for (int s = 0; s + 1 < stops.Count; s++)
                {
                    GraphPath leg = Search(c, g, stops[s], costs, avoided, stops[s + 1], guess).PathTo(g, stops[s], stops[s + 1]);
                    if (leg == null) return null;
                    found = found == null ? leg : Join(found, leg);
                }
            }
            return found != null && found.Cost <= within ? found : null;
        }

        private static GraphPath Join(GraphPath first, GraphPath then) =>
            new GraphPath(first.NodeList.Concat(then.NodeList.Skip(1)).ToList(), first.EdgeList.Concat(then.EdgeList).ToList(), first.Cost + then.Cost);

        private static GraphPath Longest(CallContext c, GraphValue.Indexed g, int start, int end, Costs costs, bool[] avoided)
        {
            List<int> order = Ordered(g, costs, out List<int> cycle);
            if (order == null) throw c.Error($"longest needs a graph with no cycles, and these nodes go round in one: {CycleText(g, cycle)}.", ErrorTypes.Value);
            var best = Enumerable.Repeat(double.NegativeInfinity, g.Count).ToArray();
            var previous = new int[g.Count];
            var by = new GraphEdge[g.Count];
            best[start] = 0;
            foreach (int a in order)
            {
                if (double.IsNegativeInfinity(best[a])) continue;
                foreach (var e in g.Out[a])
                {
                    if ((avoided != null && avoided[e.To]) || !costs.Keeps(e.Edge)) continue;
                    double through = best[a] + costs.Of(e.Edge);
                    if (through <= best[e.To]) continue;
                    best[e.To] = through;
                    previous[e.To] = a;
                    by[e.To] = e.Edge;
                }
            }
            if (double.IsNegativeInfinity(best[end])) return null;
            var nodes = new List<object>();
            var edges = new List<GraphEdge>();
            for (int at = end; ; at = previous[at])
            {
                nodes.Add(g.Nodes[at]);
                if (at == start) break;
                edges.Add(by[at]);
            }
            nodes.Reverse();
            edges.Reverse();
            return new GraphPath(nodes, edges, best[end]);
        }

        /// <summary>The most routes ->paths() will look through before asking for within: or limit:.</summary>
        private const int MaxRoutes = 100_000;

        /// <summary>->paths(): every simple route, cheapest first.</summary>
        private static List<object> Routes(CallContext c, GraphValue graph)
        {
            GraphValue.Indexed g = graph.Index;
            int start = NodeIndex(c, graph, c.Arg(0, "from"), "from"), end = NodeIndex(c, graph, c.Arg(1, "to"), "to");
            var costs = new Costs(c, OptionalFn(c, 2, "by"), false, OptionalFn(c, 3, "where"));
            var blocked = new bool[g.Count];
            if (OptionalList(c, 4, "avoid") is List<object> avoid)
                foreach (object node in avoid) blocked[NodeIndex(c, graph, node, "avoid")] = true;
            double within = c.Has(5, "within") ? c.Num(5) : double.PositiveInfinity;
            int limit = c.Has(6, "limit") ? c.Int(6) : int.MaxValue;
            bool canPrune = Enumerable.Range(0, g.Count).All(a => g.Out[a].All(e => !costs.Keeps(e.Edge) || costs.Of(e.Edge) >= 0));
            var found = new List<GraphPath>();
            var nodes = new List<int> { start };
            var edges = new List<GraphEdge>();
            var on = new bool[g.Count];
            on[start] = true;
            void Go(int at, double cost)
            {
                if (at == end)
                {
                    if (cost <= within) found.Add(new GraphPath(nodes.Select(i => g.Nodes[i]).ToList(), edges.ToList(), cost));
                    if (found.Count > MaxRoutes) throw c.Error($"There are more than {MaxRoutes} routes. Narrow them with within: or where:, or ask for the best with ->path().", ErrorTypes.Limit);
                    return;
                }
                foreach (var e in g.Out[at])
                {
                    if (on[e.To] || blocked[e.To] || !costs.Keeps(e.Edge)) continue;
                    double next = cost + costs.Of(e.Edge);
                    if (canPrune && next > within) continue;
                    on[e.To] = true;
                    nodes.Add(e.To);
                    edges.Add(e.Edge);
                    Go(e.To, next);
                    edges.RemoveAt(edges.Count - 1);
                    nodes.RemoveAt(nodes.Count - 1);
                    on[e.To] = false;
                }
            }
            if (start == end) found.Add(new GraphPath(new List<object> { g.Nodes[start] }, new List<GraphEdge>(), 0));
            else Go(start, 0);
            return found.OrderBy(p => p.Cost).Take(limit).Cast<object>().ToList();
        }

        private static List<List<object>> Groups(GraphValue graph, bool strong)
        {
            GraphValue.Indexed g = graph.Index;
            int n = g.Count;
            var group = new int[n];
            if (!strong || !graph.Directed)
            {
                Array.Fill(group, -1);
                int next = 0;
                for (int s = 0; s < n; s++)
                {
                    if (group[s] >= 0) continue;
                    var stack = new Stack<int>();
                    stack.Push(s);
                    group[s] = next;
                    while (stack.Count > 0)
                    {
                        int a = stack.Pop();
                        foreach (var e in g.Out[a].Concat(g.In[a]))
                            if (group[e.To] < 0)
                            {
                                group[e.To] = next;
                                stack.Push(e.To);
                            }
                    }
                    next++;
                }
            }
            else
            {
                // Tarjan's strongly connected groups.
                var index = Enumerable.Repeat(-1, n).ToArray();
                var low = new int[n];
                var onStack = new bool[n];
                var stack = new Stack<int>();
                int counter = 0, next = 0;
                Array.Fill(group, -1);
                void Visit(int a)
                {
                    index[a] = low[a] = counter++;
                    stack.Push(a);
                    onStack[a] = true;
                    foreach (var e in g.Out[a])
                    {
                        if (index[e.To] < 0)
                        {
                            Visit(e.To);
                            low[a] = Math.Min(low[a], low[e.To]);
                        }
                        else if (onStack[e.To]) low[a] = Math.Min(low[a], index[e.To]);
                    }
                    if (low[a] != index[a]) return;
                    int member;
                    do
                    {
                        member = stack.Pop();
                        onStack[member] = false;
                        group[member] = next;
                    }
                    while (member != a);
                    next++;
                }
                for (int a = 0; a < n; a++)
                    if (index[a] < 0) Visit(a);
            }
            return Enumerable.Range(0, n).GroupBy(i => group[i]).OrderBy(grp => grp.Min()).Select(grp => grp.OrderBy(i => i).Select(i => g.Nodes[i]).ToList()).ToList();
        }

        /// <summary>->cycles(): each simple cycle once, starting from its earliest node.</summary>
        private static List<object> Cycles(CallContext c, GraphValue graph, int limit)
        {
            GraphValue.Indexed g = graph.Index;
            var found = new List<object>();
            var nodes = new List<int>();
            var edges = new List<GraphEdge>();
            var on = new bool[g.Count];
            var costs = new Costs(c, null, false, null);
            bool Go(int start, int at, double cost)
            {
                foreach (var e in g.Out[at])
                {
                    if (e.To < start) continue;
                    if (e.To == start)
                    {
                        // A two-way graph's cycle has three nodes or more, and is found once: the way round whose second node came first.
                        if (!graph.Directed && (nodes.Count < 3 || nodes[1] > nodes[^1])) continue;
                        if (!graph.Directed && nodes.Count == 1) continue;
                        var path = new GraphPath(nodes.Append(start).Select(i => g.Nodes[i]).ToList(), edges.Append(e.Edge).ToList(), cost + costs.Of(e.Edge));
                        found.Add(path);
                        if (found.Count >= limit) return true;
                        if (found.Count > MaxRoutes) throw c.Error($"There are more than {MaxRoutes} cycles. Ask for fewer with limit:.", ErrorTypes.Limit);
                        continue;
                    }
                    if (on[e.To]) continue;
                    on[e.To] = true;
                    nodes.Add(e.To);
                    edges.Add(e.Edge);
                    bool stop = Go(start, e.To, cost + costs.Of(e.Edge));
                    edges.RemoveAt(edges.Count - 1);
                    nodes.RemoveAt(nodes.Count - 1);
                    on[e.To] = false;
                    if (stop) return true;
                }
                return false;
            }
            for (int s = 0; s < g.Count; s++)
            {
                if (limit <= 0) break;
                nodes.Clear();
                nodes.Add(s);
                on[s] = true;
                bool stop = Go(s, s, 0);
                on[s] = false;
                if (stop) break;
            }
            return found;
        }

        private static GraphValue Tree(CallContext c, GraphValue graph, ICallable by, bool largest)
        {
            if (graph.Directed) throw c.Error("->tree() joins the nodes of a two-way graph, and this graph's edges go one way.", ErrorTypes.Value);
            GraphValue.Indexed g = graph.Index;
            var costs = new Costs(c, by, false, null);
            var edges = graph.Edges.Select((e, i) => (Edge: e, Order: i, Cost: costs.Of(e))).ToList();
            edges = (largest ? edges.OrderByDescending(e => e.Cost) : edges.OrderBy(e => e.Cost)).ThenBy(e => e.Order).ToList();
            var parent = Enumerable.Range(0, g.Count).ToArray();
            int Root(int a) => parent[a] == a ? a : parent[a] = Root(parent[a]);
            GraphValue result = GraphValue.Of(false, graph.NodeType, graph.EdgeType).AddAll(graph.Nodes);
            foreach (var (edge, _, _) in edges)
            {
                int a = Root(g.IndexOf(edge.From)), b = Root(g.IndexOf(edge.To));
                if (a == b) continue;
                parent[a] = b;
                result = result.Connect(edge.From, edge.To, edge.Value);
            }
            var places = graph.Nodes.Where(n => graph.PositionOf(n) != null).ToDictionary(GraphValue.Key, n => graph.PositionOf(n).Value, SetValue.ItemComparer.Instance);
            return places.Count > 0 ? result.WithPositions(places) : result;
        }

        private static object Middle(CallContext c, GraphValue graph)
        {
            GraphValue.Indexed g = graph.Index;
            if (g.Count == 0) throw c.Error("An empty graph has no middle.", ErrorTypes.Value);
            var costs = new Costs(c, OptionalFn(c, 0, "by"), false, OptionalFn(c, 1, "where"));
            string measure = c.Has(2, "measure") ? Values.ToStr(c.Arg(2, "measure")) : "farthest";
            int n = g.Count;
            var score = new double[n];
            if (measure == "between")
            {
                // Brandes: how many of the best routes between other nodes pass through each node (shared out when several tie).
                for (int s = 0; s < n; s++)
                {
                    Reach reach = Search(c, g, s, costs, null);
                    var paths = new double[n];
                    var order = Enumerable.Range(0, n).Where(reach.Reached).OrderBy(i => reach.Cost[i]).ToList();
                    paths[s] = 1;
                    var before = Enumerable.Range(0, n).Select(_ => new List<int>()).ToArray();
                    foreach (int a in order)
                        foreach (var e in g.Out[a])
                        {
                            if (!costs.Keeps(e.Edge) || !reach.Reached(e.To) || e.To == s) continue;
                            if (Math.Abs(reach.Cost[a] + costs.Of(e.Edge) - reach.Cost[e.To]) < 1e-9 && reach.Cost[e.To] > reach.Cost[a] - 1e-12 && a != e.To)
                            {
                                paths[e.To] += paths[a];
                                before[e.To].Add(a);
                            }
                        }
                    var share = new double[n];
                    for (int k = order.Count - 1; k >= 0; k--)
                    {
                        int w = order[k];
                        foreach (int v in before[w]) share[v] += paths[v] / paths[w] * (1 + share[w]);
                        if (w != s) score[w] += share[w];
                    }
                }
                if (!graph.Directed) for (int i = 0; i < n; i++) score[i] /= 2;
                double most = score.Max();
                return Pick(c, g, Enumerable.Range(0, n).Where(i => Math.Abs(score[i] - most) < 1e-9));
            }
            if (measure is not ("farthest" or "total")) throw c.Error($"measure: is farthest, total or between, not {measure}.", ErrorTypes.Argument);
            for (int s = 0; s < n; s++)
            {
                Reach reach = Search(c, g, s, costs, null);
                int missed = Enumerable.Range(0, n).FirstOrDefault(i => !reach.Reached(i), -1);
                if (missed >= 0)
                    throw c.Error($"{GraphEdge.NodeText(g.Nodes[s])} can't reach {GraphEdge.NodeText(g.Nodes[missed])}, so no node is in the middle of every other. Find the middle of each piece: $graph->groups()->map(fn(group) => $graph->only(group)->middle()).", ErrorTypes.Value);
                score[s] = measure == "farthest" ? reach.Cost.Max() : reach.Cost.Sum();
            }
            double least = score.Min();
            return Pick(c, g, Enumerable.Range(0, n).Where(i => Math.Abs(score[i] - least) < 1e-9));
        }

        private static object Pick(CallContext c, GraphValue.Indexed g, IEnumerable<int> best) =>
            c.Bool(3) ? best.Select(i => g.Nodes[i]).ToList() : g.Nodes[best.First()];
    }
}
