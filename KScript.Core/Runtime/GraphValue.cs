using System.Collections;
using System.Collections.Immutable;
using System.Text;

using KScript.Syntax;
using KScript.Syntax.Text;

namespace KScript.Runtime
{
    /// <summary>
    /// A graph: nodes joined by edges, each edge carrying a value (a plain weight, a record, or nothing). Written as a
    /// <c>```graph</c> block, made from pairs with <c>$pairs as graph</c>, or built with <c>-&gt;add()</c> and
    /// <c>-&gt;connect()</c>. Nodes are any values and match with <c>===</c>, as set items do, and keep the order they
    /// were added in, as edges do. <c>-&gt;add()</c>, <c>-&gt;connect()</c>, <c>-&gt;disconnect()</c> and <c>-&gt;remove()</c>
    /// change the graph they are called on, as setting a map's field changes the map (see <see cref="Become"/>); every
    /// other method gives a new graph that shares what it can with the old one. Two-way graphs (<c>--</c>) keep each edge once and read it from either end; one-way graphs
    /// (<c>-&gt;</c>, or <c>graph(directed)</c>) keep the direction.
    /// </summary>
    public sealed class GraphValue : IKObject, IEnumerable<object>, IOwned
    {
        // Who holds the graph, so a change to one that two variables hold copies it first (see Ownership).
        private object owner;

        object IOwned.Owner
        {
            get => owner;
            set => owner = value;
        }

        bool IOwned.Holds
        {
            get => false;
            set { }
        }

        /// <summary>Another graph holding the same nodes and edges. The parts never change, so they are shared.</summary>
        internal GraphValue Copy() => new GraphValue(nodeAt, nodes, nextNode, edges, edgeAt, nextEdge, positions, Directed, NodeType, EdgeType) { indexed = indexed };

        private static readonly IEqualityComparer<object> Same = SetValue.ItemComparer.Instance;

        /// <summary>The empty two-way graph each new graph starts from. Never handed out, since a script can change a graph it holds.</summary>
        private static readonly GraphValue Empty = new GraphValue(
            ImmutableDictionary.Create<object, long>(Same), ImmutableSortedDictionary<long, object>.Empty, 0,
            ImmutableSortedDictionary<long, GraphEdge>.Empty, ImmutableDictionary.Create<EdgeKey, long>(EdgeKey.Comparer), 0,
            ImmutableDictionary.Create<object, Position>(Same), false, null, null);

        /// <summary>Stands for null in the look-ups, which can't hold null.</summary>
        private static readonly object NullNode = new object();

        internal static object Key(object node) => Values.Unwrap(node) ?? NullNode;

        /// <summary>Where a node was placed, by <c>-&gt;arrange()</c>, <c>-&gt;add(x:, y:)</c> or a drawing.</summary>
        public readonly record struct Position(double X, double Y)
        {
            public Dictionary<string, object> ToValue() => new Dictionary<string, object>(StringComparer.Ordinal) { ["x"] = X, ["y"] = Y };
        }

        private ImmutableDictionary<object, long> nodeAt;
        private ImmutableSortedDictionary<long, object> nodes;
        private long nextNode;
        private ImmutableSortedDictionary<long, GraphEdge> edges;
        private ImmutableDictionary<EdgeKey, long> edgeAt;
        private long nextEdge;
        private ImmutableDictionary<object, Position> positions;
        private Indexed indexed;

        private GraphValue(ImmutableDictionary<object, long> nodeAt, ImmutableSortedDictionary<long, object> nodes, long nextNode,
            ImmutableSortedDictionary<long, GraphEdge> edges, ImmutableDictionary<EdgeKey, long> edgeAt, long nextEdge,
            ImmutableDictionary<object, Position> positions, bool directed, string nodeType, string edgeType)
        {
            this.nodeAt = nodeAt;
            this.nodes = nodes;
            this.nextNode = nextNode;
            this.edges = edges;
            this.edgeAt = edgeAt;
            this.nextEdge = nextEdge;
            this.positions = positions;
            Directed = directed;
            NodeType = nodeType;
            EdgeType = edgeType;
        }

        private GraphValue With(ImmutableDictionary<object, long> nodeAt = null, ImmutableSortedDictionary<long, object> nodes = null, long? nextNode = null,
            ImmutableSortedDictionary<long, GraphEdge> edges = null, ImmutableDictionary<EdgeKey, long> edgeAt = null, long? nextEdge = null,
            ImmutableDictionary<object, Position> positions = null) =>
            new GraphValue(nodeAt ?? this.nodeAt, nodes ?? this.nodes, nextNode ?? this.nextNode, edges ?? this.edges, edgeAt ?? this.edgeAt,
                nextEdge ?? this.nextEdge, positions ?? this.positions, Directed, NodeType, EdgeType);

        public string TypeName => Metadata.KType.Graph;

        /// <summary>True when edges go one way: from <c>-&gt;</c> lines or <c>graph(directed)</c>.</summary>
        public bool Directed { get; }

        /// <summary>The type every node was converted to, from <c>graph(of: City)</c>, or null.</summary>
        public string NodeType { get; }

        /// <summary>The type every edge's value was converted to, from <c>graph(edge: Road)</c>, or null.</summary>
        public string EdgeType { get; }

        public int NodeCount => nodes.Count;

        public int EdgeCount => edges.Count;

        public IEnumerable<object> Nodes => nodes.Values;

        public IEnumerable<GraphEdge> Edges => edges.Values;

        /// <summary>An empty graph of the given kind.</summary>
        public static GraphValue Of(bool directed = false, string nodeType = null, string edgeType = null) =>
            new GraphValue(Empty.nodeAt, Empty.nodes, 0, Empty.edges, Empty.edgeAt, 0, Empty.positions, directed, nodeType, edgeType);

        /// <summary>
        /// This graph changed to hold what <paramref name="next"/> holds (made from it by a method that gives a new
        /// graph), for <c>$graph-&gt;connect(a, b)</c>: every variable holding this graph sees the change, as with a map.
        /// The parts are shared with <paramref name="next"/>, which never changes, so this costs nothing to copy.
        /// </summary>
        internal GraphValue Become(GraphValue next)
        {
            if (ReferenceEquals(next, this)) return this;
            if (ReferenceEquals(this, Empty)) throw new InvalidOperationException("The shared empty graph can't change.");
            nodeAt = next.nodeAt;
            nodes = next.nodes;
            nextNode = next.nextNode;
            edges = next.edges;
            edgeAt = next.edgeAt;
            nextEdge = next.nextEdge;
            positions = next.positions;
            indexed = null;
            return this;
        }

        /// <summary>The same nodes and edges, remembered with these types (each already converted).</summary>
        public GraphValue WithTypes(string nodeType, string edgeType) => nodeType == NodeType && edgeType == EdgeType ? this
            : new GraphValue(nodeAt, nodes, nextNode, edges, edgeAt, nextEdge, positions, Directed, nodeType, edgeType);

        /// <summary>The same graph as a one-way or two-way graph. A two-way graph made one-way keeps each edge both ways.</summary>
        public GraphValue WithDirection(bool directed)
        {
            if (directed == Directed) return this;
            GraphValue result = Of(directed, NodeType, EdgeType).AddAll(Nodes);
            foreach (GraphEdge edge in Edges)
            {
                result = result.Connect(edge.From, edge.To, edge.Value);
                if (directed) result = result.Connect(edge.To, edge.From, edge.Value);
            }
            return result.WithPositions(positions);
        }

        public bool Contains(object node) => nodeAt.ContainsKey(Key(node));

        public GraphValue Add(object node)
        {
            node = Values.Unwrap(node);
            if (nodeAt.ContainsKey(Key(node))) return this;
            return With(nodeAt.Add(Key(node), nextNode), nodes.Add(nextNode, node), nextNode + 1);
        }

        public GraphValue AddAll(IEnumerable<object> values)
        {
            GraphValue result = this;
            foreach (object value in values) result = result.Add(value);
            return result;
        }

        /// <summary>Every node and edge of both graphs; where both have an edge between two nodes, <paramref name="other"/>'s wins.</summary>
        public GraphValue Merge(GraphValue other)
        {
            GraphValue result = AddAll(other.Nodes);
            foreach (GraphEdge edge in other.Edges) result = result.Connect(edge.From, edge.To, edge.Value);
            foreach (KeyValuePair<object, Position> place in other.positions) result = result.With(positions: result.positions.SetItem(place.Key, place.Value));
            return result;
        }

        /// <summary>The graph with an edge from <paramref name="from"/> to <paramref name="to"/>, adding either node when it is new. Connecting again replaces the edge.</summary>
        public GraphValue Connect(object from, object to, object value)
        {
            from = Values.Unwrap(from);
            to = Values.Unwrap(to);
            GraphValue result = Add(from).Add(to);
            var edge = new GraphEdge(from, to, value, Directed);
            if (result.Find(from, to) is long existing)
                return result.With(edges: result.edges.SetItem(existing, edge));
            return result.With(edges: result.edges.Add(result.nextEdge, edge), edgeAt: result.edgeAt.Add(new EdgeKey(Key(from), Key(to)), result.nextEdge), nextEdge: result.nextEdge + 1);
        }

        /// <summary>Where the edge between two nodes is kept: from-to, or either way round in a two-way graph.</summary>
        private long? Find(object from, object to)
        {
            if (edgeAt.TryGetValue(new EdgeKey(Key(from), Key(to)), out long at)) return at;
            if (!Directed && edgeAt.TryGetValue(new EdgeKey(Key(to), Key(from)), out at)) return at;
            return null;
        }

        /// <summary>The edge between two nodes (either way round in a two-way graph), or null.</summary>
        public GraphEdge Edge(object from, object to) => Find(from, to) is long at ? Oriented(edges[at], from) : null;

        /// <summary>A two-way edge read from <paramref name="from"/>'s end, so .from is the node asked about.</summary>
        private GraphEdge Oriented(GraphEdge edge, object from) =>
            Directed || Same.Equals(edge.From, Values.Unwrap(from)) ? edge : edge.Turned();

        public GraphValue Disconnect(object from, object to)
        {
            if (Find(from, to) is not long at) return this;
            GraphEdge edge = edges[at];
            return With(edges: edges.Remove(at), edgeAt: edgeAt.Remove(new EdgeKey(Key(edge.From), Key(edge.To))));
        }

        /// <summary>The graph without <paramref name="node"/> and every edge that touches it.</summary>
        public GraphValue Remove(object node)
        {
            if (!nodeAt.TryGetValue(Key(node), out long at)) return this;
            ImmutableSortedDictionary<long, GraphEdge>.Builder keptEdges = edges.ToBuilder();
            ImmutableDictionary<EdgeKey, long>.Builder keptAt = edgeAt.ToBuilder();
            foreach (KeyValuePair<long, GraphEdge> entry in edges)
            {
                if (!Same.Equals(entry.Value.From, Values.Unwrap(node)) && !Same.Equals(entry.Value.To, Values.Unwrap(node))) continue;
                keptEdges.Remove(entry.Key);
                keptAt.Remove(new EdgeKey(Key(entry.Value.From), Key(entry.Value.To)));
            }
            return With(nodeAt.Remove(Key(node)), nodes.Remove(at), edges: keptEdges.ToImmutable(), edgeAt: keptAt.ToImmutable(), positions: positions.Remove(Key(node)));
        }

        public GraphValue RemoveAll(IEnumerable<object> values)
        {
            GraphValue result = this;
            foreach (object value in values) result = result.Remove(value);
            return result;
        }

        /// <summary>The graph with <paramref name="node"/> placed at <paramref name="at"/>.</summary>
        public GraphValue Place(object node, Position at) => Add(node).With(positions: Add(node).positions.SetItem(Key(node), at));

        /// <summary>The same graph with these places (any not in it are dropped).</summary>
        public GraphValue WithPositions(IReadOnlyDictionary<object, Position> places)
        {
            ImmutableDictionary<object, Position>.Builder kept = ImmutableDictionary.CreateBuilder<object, Position>(Same);
            foreach (KeyValuePair<object, Position> entry in places)
                if (nodeAt.ContainsKey(entry.Key)) kept[entry.Key] = entry.Value;
            return With(positions: kept.ToImmutable());
        }

        /// <summary>Where a node was placed, or null.</summary>
        public Position? PositionOf(object node) => positions.TryGetValue(Key(node), out Position at) ? at : null;

        public bool HasPositions => positions.Count > 0;

        /// <summary>The edges from <paramref name="node"/>: outgoing, incoming or both, each read from the node's end.</summary>
        public IEnumerable<GraphEdge> EdgesAt(object node, string direction = "outgoing")
        {
            Indexed g = Index;
            if (!g.At.TryGetValue(Key(node), out int i)) return Enumerable.Empty<GraphEdge>();
            IEnumerable<GraphEdge> found = direction switch
            {
                "incoming" => g.In[i].Select(e => e.Edge),
                "both" when Directed => g.Out[i].Concat(g.In[i]).OrderBy(e => e.Order).Select(e => e.Edge),
                _ => g.Out[i].Select(e => e.Edge),
            };
            return found;
        }

        /// <summary>The graph's nodes and edges numbered, for the searches: built once, as a graph never changes.</summary>
        internal Indexed Index => indexed ??= new Indexed(this);

        internal sealed class Indexed
        {
            public readonly object[] Nodes;
            public readonly Dictionary<object, int> At;

            /// <summary>Each node's edges, read from its end: the node they lead to, the edge, and the order it was added in.</summary>
            public readonly List<(int To, GraphEdge Edge, long Order)>[] Out;

            public readonly List<(int To, GraphEdge Edge, long Order)>[] In;

            public Indexed(GraphValue graph)
            {
                Nodes = graph.nodes.Values.ToArray();
                At = new Dictionary<object, int>(Same);
                for (int i = 0; i < Nodes.Length; i++) At[Key(Nodes[i])] = i;
                Out = Nodes.Select(_ => new List<(int, GraphEdge, long)>()).ToArray();
                In = Nodes.Select(_ => new List<(int, GraphEdge, long)>()).ToArray();
                foreach (KeyValuePair<long, GraphEdge> entry in graph.edges)
                {
                    GraphEdge edge = entry.Value;
                    int a = At[Key(edge.From)], b = At[Key(edge.To)];
                    Out[a].Add((b, edge, entry.Key));
                    In[b].Add((a, edge, entry.Key));
                    if (!graph.Directed && a != b)
                    {
                        Out[b].Add((a, edge.Turned(), entry.Key));
                        In[a].Add((b, edge.Turned(), entry.Key));
                    }
                }
            }

            public int Count => Nodes.Length;

            public int IndexOf(object node) => At.TryGetValue(Key(node), out int i) ? i : -1;
        }

        public IEnumerator<object> GetEnumerator() => nodes.Values.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        /// <summary>Same direction, same nodes, and the same edges carrying equal values, in any order.</summary>
        public override bool Equals(object obj)
        {
            if (obj is not GraphValue other || other.Directed != Directed || other.NodeCount != NodeCount || other.EdgeCount != EdgeCount) return false;
            if (!Nodes.All(other.Contains)) return false;
            foreach (GraphEdge edge in Edges)
                if (other.Edge(edge.From, edge.To) is not GraphEdge match || !Values.StrictEquals(match.Value, edge.Value)) return false;
            return true;
        }

        public override int GetHashCode()
        {
            int hash = NodeCount * 31 + EdgeCount;
            foreach (object node in Nodes) hash ^= Same.GetHashCode(node);
            return hash;
        }

        public bool TryGetMember(string name, out object value)
        {
            value = null;
            return false;
        }

        public bool TryCallMethod(CallContext call, string name, out object result)
        {
            result = null;
            return false;
        }

        /// <summary>Printed as a <c>```graph</c> block's lines, so it can be pasted back in.</summary>
        public string ToText()
        {
            var text = new StringBuilder();
            var linked = new HashSet<object>(Same);
            foreach (GraphEdge edge in Edges)
            {
                if (text.Length > 0) text.Append('\n');
                text.Append(edge.ToText());
                linked.Add(Key(edge.From));
                linked.Add(Key(edge.To));
            }
            foreach (object node in Nodes)
            {
                if (linked.Contains(Key(node))) continue;
                if (text.Length > 0) text.Append('\n');
                text.Append(GraphEdge.NodeText(node));
            }
            return text.ToString();
        }

        public override string ToString() => ToText();

        /// <summary>The graph as data: { directed, nodes, edges }, each edge { from, to } with its value's fields (or weight).</summary>
        public Dictionary<string, object> ToData()
        {
            var data = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["directed"] = Directed,
                ["nodes"] = Nodes.ToList(),
                ["edges"] = Edges.Select(e => (object)e.ToData()).ToList(),
            };
            if (HasPositions)
                data["positions"] = Nodes.Where(n => PositionOf(n) != null)
                    .Select(n => (object)new Dictionary<string, object>(StringComparer.Ordinal) { ["node"] = n, ["x"] = PositionOf(n).Value.X, ["y"] = PositionOf(n).Value.Y }).ToList();
            return data;
        }

        /// <summary>Mermaid's flowchart text for the graph.</summary>
        public string ToMermaid()
        {
            var text = new StringBuilder("graph LR");
            var ids = new Dictionary<object, string>(Same);
            string Id(object node)
            {
                if (ids.TryGetValue(Key(node), out string id)) return id;
                id = "n" + ids.Count;
                ids[Key(node)] = id;
                return id;
            }
            foreach (object node in Nodes) text.Append($"\n  {Id(node)}[\"{Values.ToStr(node).Replace("\"", "#quot;")}\"]");
            foreach (GraphEdge edge in Edges)
            {
                string label = edge.Value == null ? string.Empty : $"|{GraphEdge.ValueText(edge.Value).Replace("|", "#124;")}|";
                text.Append($"\n  {Id(edge.From)} {(Directed ? "-->" : "---")}{label} {Id(edge.To)}");
            }
            return text.ToString();
        }

        /// <summary>Graphviz DOT text for the graph.</summary>
        public string ToDot()
        {
            static string Quote(object node) => "\"" + Values.ToStr(node).Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
            var text = new StringBuilder(Directed ? "digraph {" : "graph {");
            foreach (object node in Nodes)
            {
                text.Append("\n  ").Append(Quote(node));
                if (PositionOf(node) is Position at) text.Append($" [pos=\"{Values.FormatNumber(at.X)},{Values.FormatNumber(-at.Y)}!\"]");
            }
            foreach (GraphEdge edge in Edges)
            {
                text.Append("\n  ").Append(Quote(edge.From)).Append(Directed ? " -> " : " -- ").Append(Quote(edge.To));
                if (edge.Value != null) text.Append(" [label=\"").Append(GraphEdge.ValueText(edge.Value).Replace("\"", "\\\"")).Append("\"]");
            }
            return text.Append("\n}").ToString();
        }

        /// <summary>
        /// Reads a <c>```graph</c> block into a graph: unquoted numbers are numbers, and an edge's brackets give its
        /// value (one plain value, or a map of named values and flags). Null with why when a line doesn't read.
        /// </summary>
        public static GraphValue FromText(string text, out string problem)
        {
            GraphText.Sheet sheet = GraphText.Read(text);
            problem = sheet.Problem;
            if (problem != null) return null;
            GraphValue graph = Of(sheet.Directed);
            foreach (GraphText.Line line in sheet.Lines)
            {
                object from = NodeOf(line.From);
                if (line.To == null)
                {
                    graph = graph.Add(from);
                    continue;
                }
                graph = graph.Connect(from, NodeOf(line.To), line.Parsed == null ? null : EdgeValueOf(line.Parsed, out problem));
                if (problem != null)
                {
                    problem = $"line {line.Number + 1} {problem}";
                    return null;
                }
            }
            return graph;
        }

        private static object NodeOf(GraphText.Node node) =>
            node.IsNumber ? (WholeNumbers.TryParseBig(node.Text, out object big) ? big : double.Parse(node.Text, System.Globalization.CultureInfo.InvariantCulture)) : node.Text;

        /// <summary>An edge's value from its brackets: the one value, or a map of the named values and flags.</summary>
        internal static object EdgeValueOf(IReadOnlyList<ArgumentNode> args, out string problem)
        {
            problem = null;
            if (args.Count == 1 && args[0].Name == null && !GraphText.IsFlag(args[0].Value)) return Plain(args[0].Value, ref problem);
            var map = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (ArgumentNode arg in args)
            {
                switch (arg)
                {
                    case { Name: string name }:
                        map[name] = Plain(arg.Value, ref problem);
                        break;
                    case { Value: IdentifierNode flag }:
                        map[flag.Name] = true;
                        break;
                    case { Value: UnaryNode { Operand: IdentifierNode notFlag } }:
                        map[notFlag.Name] = false;
                        break;
                }
            }
            return map;
        }

        private static object Plain(ExprNode node, ref string problem)
        {
            // A bare word is a word: (colour: red).
            if (node is IdentifierNode word) return word.Name;
            object value = TypeRules.PlainValue(node);
            if (value is TypeRules.Unplain)
            {
                problem ??= "has a value that isn't plain. An edge's brackets hold numbers, text, true and false, words, lists and maps";
                return null;
            }
            return value;
        }

        /// <summary>
        /// A list as a graph (<c>$pairs as graph</c>): each item is a pair <c>[from, to]</c>, a triple
        /// <c>[from, to, value]</c>, or a node with the nodes it links to, <c>[5, [7, 6, 2]]</c>. In a graph of one
        /// node type that isn't a list, a list second item is always the nodes linked to. A map
        /// <c>{ nodes, edges, directed }</c>, as <c>->convert(to: json)</c> writes, reads back too.
        /// </summary>
        public static GraphValue FromValue(object value, bool directed, bool listNodes, out string problem)
        {
            problem = null;
            value = Values.Unwrap(value);
            if (value is GraphValue graph) return directed && !graph.Directed ? graph.WithDirection(true) : graph;
            if (value is Dictionary<string, object> data && data.ContainsKey("edges"))
                return FromData(data, directed, out problem);
            if (value is not List<object> items)
            {
                problem = $"it needs a list of pairs such as [['London', 'Oxford'], ['Oxford', 'Bath']], but got {Values.Describe(value)}";
                return null;
            }
            GraphValue result = Of(directed);
            for (int i = 0; i < items.Count; i++)
            {
                if (Values.Unwrap(items[i]) is not List<object> item || item.Count < 2 || item.Count > 3)
                {
                    problem = $"item {i + 1} is {Values.Describe(items[i])}, not a pair [from, to], [from, to, value] or a node with its links [from, [to, to]]";
                    return null;
                }
                object from = Values.Unwrap(item[0]);
                if (item.Count == 2 && Values.Unwrap(item[1]) is List<object> links && !listNodes)
                {
                    result = result.Add(from);
                    foreach (object to in links) result = result.Connect(from, to, null);
                    continue;
                }
                result = result.Connect(from, item[1], item.Count == 3 ? item[2] : null);
            }
            return result;
        }

        private static GraphValue FromData(Dictionary<string, object> data, bool directed, out string problem)
        {
            problem = null;
            bool isDirected = directed || (data.TryGetValue("directed", out object d) && Values.Truthy(d));
            GraphValue result = Of(isDirected);
            if (data.TryGetValue("nodes", out object nodeList) && Values.Unwrap(nodeList) is List<object> nodeItems) result = result.AddAll(nodeItems);
            if (Values.Unwrap(data["edges"]) is not List<object> edgeItems)
            {
                problem = "edges needs a list of { from, to } maps";
                return null;
            }
            foreach (object item in edgeItems)
            {
                if (Values.Unwrap(item) is not Dictionary<string, object> edge || !edge.ContainsKey("from") || !edge.ContainsKey("to"))
                {
                    problem = $"each edge is a map with from and to, not {Values.Describe(item)}";
                    return null;
                }
                var rest = edge.Where(kv => kv.Key is not ("from" or "to")).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
                object value = rest.Count == 0 ? null : rest.Count == 1 && rest.ContainsKey("weight") ? rest["weight"] : rest;
                result = result.Connect(edge["from"], edge["to"], value);
            }
            if (data.TryGetValue("positions", out object places) && Values.Unwrap(places) is List<object> placeItems)
                foreach (object place in placeItems)
                    if (Values.Unwrap(place) is Dictionary<string, object> p && p.TryGetValue("node", out object node) && result.Contains(node))
                        result = result.Place(node, new Position(Values.ToNumber(p.GetValueOrDefault("x"), "x"), Values.ToNumber(p.GetValueOrDefault("y"), "y")));
            return result;
        }

        /// <summary>The graph with every node and every edge's value converted, as <c>graph(of:, edge:)</c> asks.</summary>
        internal GraphValue Map(Func<object, object> node, Func<GraphEdge, object> edge, string nodeType, string edgeType)
        {
            GraphValue result = Of(Directed, nodeType, edgeType);
            var places = new Dictionary<object, Position>(Same);
            // Each node is converted once; its edges use the converted node.
            var converted = new Dictionary<object, object>(Same);
            object Node(object n) => converted.TryGetValue(Key(n), out object done) ? done : converted[Key(n)] = node == null ? n : node(n);
            foreach (object n in Nodes)
            {
                object made = Node(n);
                result = result.Add(made);
                if (PositionOf(n) is Position at) places[Key(made)] = at;
            }
            foreach (GraphEdge e in Edges) result = result.Connect(Node(e.From), Node(e.To), e.Value == null || edge == null ? e.Value : edge(e));
            return places.Count > 0 ? result.WithPositions(places) : result;
        }

        /// <summary>Two nodes' look-up keys, the edge from one to the other.</summary>
        private readonly record struct EdgeKey(object From, object To)
        {
            public static readonly IEqualityComparer<EdgeKey> Comparer = new KeyComparer();

            private sealed class KeyComparer : IEqualityComparer<EdgeKey>
            {
                public bool Equals(EdgeKey a, EdgeKey b) => Same.Equals(a.From, b.From) && Same.Equals(a.To, b.To);

                public int GetHashCode(EdgeKey key) => Same.GetHashCode(key.From) * 31 + Same.GetHashCode(key.To);
            }
        }
    }

    /// <summary>
    /// One edge of a graph: <c>.from</c>, <c>.to</c> and the value it carries. A plain number reads as <c>.weight</c>,
    /// and a record's or a map's fields read straight through: <c>$road.distance</c>.
    /// </summary>
    public sealed class GraphEdge : IKObject
    {
        public GraphEdge(object from, object to, object value, bool directed)
        {
            From = Values.Unwrap(from);
            To = Values.Unwrap(to);
            Value = value;
            Directed = directed;
        }

        public object From { get; }

        public object To { get; }

        public object Value { get; }

        public bool Directed { get; }

        public string TypeName => Metadata.KType.GraphEdge;

        /// <summary>The same edge read from the other end.</summary>
        public GraphEdge Turned() => new GraphEdge(To, From, Value, Directed);

        /// <summary>The edge's value as a number, for a plain number edge; otherwise null.</summary>
        public double? Weight => Values.Unwrap(Value) is double or System.Numerics.BigInteger && Values.TryNumber(Values.Unwrap(Value), out double w) ? w : null;

        public bool TryGetMember(string name, out object value)
        {
            switch (name)
            {
                case "from": value = From; return true;
                case "to": value = To; return true;
                case "value": value = Value; return true;
                case "weight" when Weight != null: value = Value; return true;
            }
            switch (Values.Unwrap(Value))
            {
                case Dictionary<string, object> map when map.TryGetValue(name, out value):
                    return true;
                case IKObject inner when inner.TryGetMember(name, out value):
                    return true;
            }
            value = null;
            return false;
        }

        public bool TryCallMethod(CallContext call, string name, out object result)
        {
            result = null;
            return false;
        }

        /// <summary>The edge as a block's line: <c>London -- Oxford (distance: 57, lit)</c>.</summary>
        public string ToText() => $"{NodeText(From)} {(Directed ? GraphText.OneWay : GraphText.TwoWay)} {NodeText(To)}" + (Value == null ? string.Empty : $" ({ValueText(Value)})");

        public override string ToString() => ToText();

        public Dictionary<string, object> ToData()
        {
            var data = new Dictionary<string, object>(StringComparer.Ordinal) { ["from"] = From, ["to"] = To };
            switch (Values.Unwrap(Value))
            {
                case null: break;
                case Dictionary<string, object> map:
                    foreach (var kv in map) data[kv.Key] = kv.Value;
                    break;
                default:
                    data[Weight != null ? "weight" : "value"] = Value;
                    break;
            }
            return data;
        }

        internal static string NodeText(object node) => Values.Unwrap(node) switch
        {
            string s => GraphText.Write(s),
            double or System.Numerics.BigInteger => Values.ToStr(node),
            _ => GraphText.Write(Values.ToStr(node)),
        };

        /// <summary>What an edge carries, as written in its brackets: <c>57</c>, or <c>distance: 57, lit</c>.</summary>
        internal static string ValueText(object value) => Values.Unwrap(value) switch
        {
            Dictionary<string, object> map => string.Join(", ", map.Select(kv => Values.Unwrap(kv.Value) switch
            {
                true => kv.Key,
                false => "not " + kv.Key,
                var v => $"{kv.Key}: {Literal(v)}",
            })),
            var v => Literal(v),
        };

        private static string Literal(object value) => Values.Unwrap(value) switch
        {
            string s => "'" + s.Replace("\\", "\\\\").Replace("'", "\\'") + "'",
            null => "null",
            _ => Values.ToStr(value),
        };
    }

    /// <summary>A route through a graph, from <c>-&gt;path()</c>: its nodes, its edges, what it costs and how many steps it takes.</summary>
    public sealed class GraphPath : IKObject, IEnumerable<object>
    {
        public GraphPath(List<object> nodes, List<GraphEdge> edges, double cost)
        {
            NodeList = nodes;
            EdgeList = edges;
            Cost = cost;
        }

        public List<object> NodeList { get; }

        public List<GraphEdge> EdgeList { get; }

        public double Cost { get; }

        public string TypeName => Metadata.KType.GraphPath;

        public bool TryGetMember(string name, out object value)
        {
            value = name switch
            {
                "nodes" => NodeList.ToList(),
                "edges" => EdgeList.Cast<object>().ToList(),
                "cost" => Cost,
                "steps" => (double)EdgeList.Count,
                "from" => NodeList.FirstOrDefault(),
                "to" => NodeList.LastOrDefault(),
                _ => null,
            };
            return name is "nodes" or "edges" or "cost" or "steps" or "from" or "to";
        }

        public bool TryCallMethod(CallContext call, string name, out object result)
        {
            result = null;
            return false;
        }

        public IEnumerator<object> GetEnumerator() => NodeList.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        /// <summary>The route as it reads: <c>London -&gt; Oxford -&gt; Bristol (131)</c>.</summary>
        public Dictionary<string, object> ToData() => new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["nodes"] = NodeList.ToList(),
            ["edges"] = EdgeList.Select(e => (object)e.ToData()).ToList(),
            ["cost"] = Cost,
        };

        public string ToText() => string.Join(" -> ", NodeList.Select(Values.ToStr)) + $" ({Values.FormatNumber(Cost)})";

        public override string ToString() => ToText();

        public override bool Equals(object obj) => obj is GraphPath other && other.Cost == Cost && other.NodeList.Count == NodeList.Count
            && other.NodeList.Zip(NodeList).All(p => Values.StrictEquals(p.First, p.Second));

        public override int GetHashCode() => NodeList.Count * 31 + Cost.GetHashCode();
    }
}
