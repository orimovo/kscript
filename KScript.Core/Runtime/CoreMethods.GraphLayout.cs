using KScript.Metadata;
using KScript.Syntax.Markup;
using KScript.Syntax.Text;

namespace KScript.Runtime
{
    public sealed partial class CorePackage
    {
        /// <summary>
        /// Graphs and pictures: <c>@graph(Office)</c> and <c>@graph(grid:)</c> make a graph from one,
        /// <c>-&gt;arrange()</c> gives each node a place, and <c>-&gt;shapes(Mask)</c> finds a drawing in a graph.
        /// </summary>
        private static class GraphLayout
        {
            /// <summary>The characters a link can be drawn with, and the two ways each one runs.</summary>
            private static readonly Dictionary<string, (int Row, int Column)[]> LinkWays = new Dictionary<string, (int, int)[]>(StringComparer.Ordinal)
            {
                ["-"] = new[] { (0, -1), (0, 1) },
                ["|"] = new[] { (-1, 0), (1, 0) },
                ["/"] = new[] { (-1, 1), (1, -1) },
                ["\\"] = new[] { (-1, -1), (1, 1) },
            };

            /// <summary>A word of a drawing: a node, where it is written.</summary>
            private sealed record Word(string Text, int Row, int Column, int Length);

            /// <summary>A mask's drawing read as words joined by links.</summary>
            private sealed class Drawing
            {
                public string Kind;
                public ScriptMap Symbols;
                public List<Word> Words = new List<Word>();
                public List<(int A, int B)> Links = new List<(int, int)>();
            }

            private static Drawing Read(CallContext call, object given, string taker)
            {
                object mask = Values.Unwrap(given);
                RecordType maskType = mask as RecordType ?? (mask as Record)?.Type;
                if (maskType is not { IsMask: true }) throw call.Error(MaskContract.NotAMask(Values.Describe(given), taker), ErrorTypes.Argument);
                if (mask is RecordType type) mask = type.Construct(call.Interpreter, Array.Empty<object>(), new ScriptMap());
                if (mask is not ScriptMap fields || !fields.TryGetValue(MaskContract.Layout, out object layoutValue) || Values.Unwrap(layoutValue) is not string layout)
                    throw call.Error($"{maskType.Name}: {MaskContract.LayoutIsText}", ErrorTypes.Argument);
                var drawing = new Drawing { Kind = maskType.Name, Symbols = new ScriptMap(StringComparer.Ordinal) };
                if (fields.TryGetValue(MaskContract.Symbols, out object symbolsValue) && Values.Unwrap(symbolsValue) is ScriptMap symbols)
                    foreach (var entry in symbols) drawing.Symbols[entry.Key] = entry.Value;
                List<List<string[]>> layers = MaskLayout.Layers(layout);
                if (layers.Count != 1) throw call.Error($"{drawing.Kind}: a graph is drawn on one layer, with no blank lines in its layout.", ErrorTypes.Argument);
                List<string[]> rows = layers[0];
                bool IsLink(string cell) => drawing.Symbols.TryGetValue(cell, out object meaning) && Values.Unwrap(meaning) is LinkSymbol;
                foreach (var entry in drawing.Symbols)
                    if (Values.Unwrap(entry.Value) is LinkSymbol && !LinkWays.ContainsKey(entry.Key))
                        throw call.Error($"{drawing.Kind}'s symbols: '{entry.Key}' can't be a link. A link is drawn with - (across), | (down), / or \\ (on the slant).", ErrorTypes.Argument);

                var wordAt = new Dictionary<(int, int), int>();
                for (int r = 0; r < rows.Count; r++)
                {
                    int c = 0;
                    while (c < rows[r].Length)
                    {
                        if (rows[r][c].Trim().Length == 0 || IsLink(rows[r][c]))
                        {
                            c++;
                            continue;
                        }
                        int start = c;
                        while (c < rows[r].Length && rows[r][c].Trim().Length > 0 && !IsLink(rows[r][c])) c++;
                        drawing.Words.Add(new Word(string.Concat(rows[r].Skip(start).Take(c - start)), r, start, c - start));
                        for (int k = start; k < c; k++) wordAt[(r, k)] = drawing.Words.Count - 1;
                    }
                }
                ReadLinks(call, drawing, rows, wordAt);
                if (drawing.Words.Count == 0) throw call.Error(MaskContract.EmptyLayout, ErrorTypes.Argument);
                return drawing;
            }

            private static void ReadLinks(CallContext call, Drawing drawing, List<string[]> rows, Dictionary<(int, int), int> wordAt)
            {
                bool IsLink(string cell) => drawing.Symbols.TryGetValue(cell, out object meaning) && Values.Unwrap(meaning) is LinkSymbol;
                string Cell(int r, int c) => r >= 0 && r < rows.Count && c >= 0 && c < rows[r].Length ? rows[r][c] : " ";
                var seen = new HashSet<(int, int)>();
                for (int r = 0; r < rows.Count; r++)
                    for (int c = 0; c < rows[r].Length; c++)
                    {
                        if (!IsLink(rows[r][c])) continue;
                        var ends = new List<int>();
                        foreach ((int dr, int dc) in LinkWays[rows[r][c]])
                        {
                            int rr = r, cc = c;
                            while (Cell(rr, cc) == rows[r][c]) { rr += dr; cc += dc; }
                            if (!wordAt.TryGetValue((rr, cc), out int word))
                                throw call.Error($"{drawing.Kind}: the '{rows[r][c]}' on line {r + 1}, column {c + 1} doesn't reach a node at both ends. Draw a link from one name to another: a---b.", ErrorTypes.Argument);
                            ends.Add(word);
                        }
                        (int a, int b) = (Math.Min(ends[0], ends[1]), Math.Max(ends[0], ends[1]));
                        if (a != b && seen.Add((a, b))) drawing.Links.Add((a, b));
                    }
            }

            private static object NodeOf(string text) =>
                double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double number) ? number : text;

            /// <summary>The node of <paramref name="graph"/> written as <paramref name="text"/>, or -1.</summary>
            private static int Named(GraphValue.Indexed g, string text)
            {
                int exact = g.IndexOf(text);
                if (exact >= 0) return exact;
                for (int i = 0; i < g.Count; i++)
                    if (Values.ToStr(g.Nodes[i]) == text) return i;
                return -1;
            }

            /// <summary>@graph(Office) and @graph(grid: $rows, open: '.').</summary>
            public static GraphValue Make(CallContext call)
            {
                bool hasMask = call.Has(0, "mask") && call.Arg(0, "mask") != null, hasGrid = call.Has(1, "grid");
                if (hasMask == hasGrid) throw call.Error("@graph() makes a graph from a drawing, @graph(Office), or from a grid, @graph(grid: $rows, open: '.'): give one of them.", ErrorTypes.Argument);
                if (hasMask)
                {
                    if (call.Has(2, "open") || call.Bool(3) || call.Has(4, "by")) throw call.Error("open:, diagonal and by: are for a grid. A drawing's links say which nodes are joined.", ErrorTypes.Argument);
                    Drawing drawing = Read(call, call.Arg(0, "mask"), "@graph()");
                    if (drawing.Words.FirstOrDefault(w => drawing.Symbols.ContainsKey(w.Text)) is Word placeholder)
                        throw call.Error($"@graph({drawing.Kind}) makes the nodes it draws, so '{placeholder.Text}' can't stand for another node in symbols. Write the node's own name, or find the shape in a graph with $graph->shapes({drawing.Kind}).", ErrorTypes.Argument);
                    GraphValue graph = GraphValue.Of();
                    foreach (Word word in drawing.Words) graph = graph.Place(NodeOf(word.Text), new GraphValue.Position(word.Column, word.Row));
                    foreach ((int a, int b) in drawing.Links) graph = graph.Connect(NodeOf(drawing.Words[a].Text), NodeOf(drawing.Words[b].Text), null);
                    return graph;
                }

                if (!call.Has(2, "open")) throw call.Error("Say which cells can be stood on: @graph(grid: $rows, open: '.'), or open: ['.', 'S', 'E'].", ErrorTypes.Argument);
                object open = call.Arg(2, "open");
                bool Open(object cell) => Values.Unwrap(open) is List<object> any ? any.Any(o => Values.LooseEquals(cell, o)) : SymbolMatches(call, open, cell);
                ICallable by = Values.Unwrap(call.Arg(4, "by")) as ICallable;
                var rows = new List<List<object>>();
                foreach (object row in Values.Unwrap(call.Arg(1, "grid")) as List<object> ?? throw call.Error($"grid: needs a list of rows, such as $text->grid(), but got {Values.Describe(call.Arg(1, "grid"))}.", ErrorTypes.Argument))
                    rows.Add(Values.Unwrap(row) switch
                    {
                        List<object> cells => cells,
                        string text => text.Select(ch => (object)ch.ToString()).ToList(),
                        _ => throw call.Error($"grid: each row is a list of cells or a line of text, not {Values.Describe(row)}.", ErrorTypes.Argument),
                    });
                ScriptMap Point(int r, int c) => new ScriptMap(StringComparer.Ordinal) { ["row"] = (double)r, ["column"] = (double)c };
                GraphValue result = GraphValue.Of();
                for (int r = 0; r < rows.Count; r++)
                    for (int c = 0; c < rows[r].Count; c++)
                        if (Open(rows[r][c])) result = result.Place(Point(r, c), new GraphValue.Position(c, r));
                var steps = new List<(int, int)> { (0, 1), (1, 0) };
                if (call.Bool(3)) steps.AddRange(new[] { (1, 1), (1, -1) });
                bool IsOpen(int r, int c) => r >= 0 && r < rows.Count && c >= 0 && c < rows[r].Count && Open(rows[r][c]);
                for (int r = 0; r < rows.Count; r++)
                    for (int c = 0; c < rows[r].Count; c++)
                    {
                        if (!IsOpen(r, c)) continue;
                        foreach ((int dr, int dc) in steps)
                        {
                            if (!IsOpen(r + dr, c + dc)) continue;
                            object from = Point(r, c), to = Point(r + dr, c + dc);
                            object cost = by == null ? null : call.Call(by, from, to);
                            result = result.Connect(from, to, cost);
                        }
                    }
                return result;
            }

            /// <summary>->arrange(grid | Mask, pin:).</summary>
            public static GraphValue Arrange(CallContext call, GraphValue graph)
            {
                GraphValue.Indexed g = graph.Index;
                bool hasMask = call.Has(0, "mask") && call.Arg(0, "mask") != null, grid = call.Bool(1);
                if (hasMask && grid) throw call.Error("Arrange by a grid or by a mask's drawing, not both.", ErrorTypes.Argument);
                var places = new Dictionary<int, (double X, double Y)>();
                if (grid) places = Unfold(call, g);
                else if (hasMask)
                {
                    Drawing drawing = Read(call, call.Arg(0, "mask"), "->arrange()");
                    var drawnAt = new Dictionary<int, int>();
                    for (int w = 0; w < drawing.Words.Count; w++)
                    {
                        Word word = drawing.Words[w];
                        int node = Named(g, word.Text);
                        if (node < 0) throw call.Error($"{drawing.Kind} draws {word.Text}, which isn't a node of this graph.", ErrorTypes.Value);
                        if (places.ContainsKey(node)) throw call.Error($"{drawing.Kind} draws {word.Text} twice.", ErrorTypes.Value);
                        places[node] = (word.Column, word.Row);
                        drawnAt[w] = node;
                    }
                    if (Enumerable.Range(0, g.Count).FirstOrDefault(i => !places.ContainsKey(i), -1) is int missing && missing >= 0)
                        throw call.Error($"{drawing.Kind} doesn't draw {GraphEdge.NodeText(g.Nodes[missing])}. Draw every node of the graph.", ErrorTypes.Value);
                    foreach ((int a, int b) in drawing.Links)
                        if (graph.Edge(g.Nodes[drawnAt[a]], g.Nodes[drawnAt[b]]) == null && graph.Edge(g.Nodes[drawnAt[b]], g.Nodes[drawnAt[a]]) == null)
                            throw call.Error($"{drawing.Kind} links {drawing.Words[a].Text} and {drawing.Words[b].Text}, but the graph has no edge between them.", ErrorTypes.Value);
                }
                else
                {
                    if (!graph.HasPositions) throw call.Error("Say how to arrange the graph: ->arrange(grid), or ->arrange(Office) for a mask's drawing.", ErrorTypes.Argument);
                    for (int i = 0; i < g.Count; i++)
                        if (graph.PositionOf(g.Nodes[i]) is GraphValue.Position at) places[i] = (at.X, at.Y);
                }
                if (call.Has(2, "pin") && call.Arg(2, "pin") != null) places = Pinned(call, g, places, call.Map(2));
                var result = new Dictionary<object, GraphValue.Position>(SetValue.ItemComparer.Instance);
                foreach (var entry in places) result[GraphValue.Key(g.Nodes[entry.Key])] = new GraphValue.Position(entry.Value.X, entry.Value.Y);
                return graph.WithPositions(result);
            }

            /// <summary>
            /// A graph whose nodes link up, down, left and right, laid out in rows and columns: a corner at 0, 0, its
            /// first neighbour along x. Each node's place follows from how far it is from two corners.
            /// </summary>
            private static Dictionary<int, (double, double)> Unfold(CallContext call, GraphValue.Indexed g)
            {
                int n = g.Count;
                var places = new Dictionary<int, (double, double)>();
                if (n == 0) return places;
                var near = Enumerable.Range(0, n).Select(i => g.Out[i].Concat(g.In[i]).Select(e => e.To).Where(j => j != i).Distinct().ToList()).ToArray();
                KScriptException NotAGrid(string why) => call.Error($"This graph isn't a grid of rows and columns: {why}.", ErrorTypes.Value);
                if (near.Any(l => l.Count > 4)) throw NotAGrid($"{GraphEdge.NodeText(g.Nodes[Array.FindIndex(near, l => l.Count > 4)])} has more than four neighbours");
                int[] Distances(int from)
                {
                    var d = Enumerable.Repeat(-1, n).ToArray();
                    var queue = new Queue<int>();
                    d[from] = 0;
                    queue.Enqueue(from);
                    while (queue.Count > 0)
                    {
                        int a = queue.Dequeue();
                        foreach (int b in near[a])
                            if (d[b] < 0)
                            {
                                d[b] = d[a] + 1;
                                queue.Enqueue(b);
                            }
                    }
                    return d;
                }
                int least = near.Min(l => l.Count);
                int corner = Array.FindIndex(near, l => l.Count == least);
                int[] fromCorner = Distances(corner);
                if (fromCorner.Any(d => d < 0)) throw NotAGrid("it is in separate pieces");
                if (n == 1)
                {
                    places[0] = (0, 0);
                    return places;
                }
                if (least == 1)
                {
                    // One row: a line of nodes.
                    for (int i = 0; i < n; i++) places[i] = (fromCorner[i], 0);
                }
                else
                {
                    if (least != 2) throw NotAGrid("it has no corner, a node with two neighbours");
                    int b = near[corner][1];
                    int[] fromB = Distances(b);
                    int other = Enumerable.Range(0, n).Where(i => i != corner && near[i].Count == 2 && fromB[i] == fromCorner[i] + 1)
                        .OrderBy(i => fromCorner[i]).FirstOrDefault(-1);
                    if (other < 0) throw NotAGrid("its corners don't line up");
                    int[] fromOther = Distances(other);
                    int across = fromCorner[other];
                    for (int i = 0; i < n; i++)
                    {
                        int twice = fromCorner[i] - fromOther[i] + across;
                        if (twice % 2 != 0) throw NotAGrid($"{GraphEdge.NodeText(g.Nodes[i])} doesn't sit on a row and a column");
                        int x = twice / 2;
                        places[i] = (x, fromCorner[i] - x);
                    }
                }
                var taken = new HashSet<(double, double)>();
                foreach (var entry in places)
                    if (!taken.Add(entry.Value)) throw NotAGrid($"two nodes would sit at {entry.Value.Item1}, {entry.Value.Item2}");
                for (int a = 0; a < n; a++)
                    foreach (int b in near[a])
                        if (Math.Abs(places[a].Item1 - places[b].Item1) + Math.Abs(places[a].Item2 - places[b].Item2) != 1)
                            throw NotAGrid($"{GraphEdge.NodeText(g.Nodes[a])} and {GraphEdge.NodeText(g.Nodes[b])} are linked but wouldn't sit side by side");
                return places;
            }

            /// <summary>The eight ways a picture can be turned and flipped.</summary>
            private static readonly Func<double, double, (double, double)>[] Turns =
            {
                (x, y) => (x, y), (x, y) => (-y, x), (x, y) => (-x, -y), (x, y) => (y, -x),
                (x, y) => (-x, y), (x, y) => (x, -y), (x, y) => (y, x), (x, y) => (-y, -x),
            };

            private static Dictionary<int, (double, double)> Pinned(CallContext call, GraphValue.Indexed g, Dictionary<int, (double X, double Y)> places, ScriptMap pins)
            {
                var wanted = new List<(int Node, double X, double Y)>();
                foreach (var pin in pins)
                {
                    int node = Named(g, pin.Key);
                    if (node < 0) throw call.Error($"pin: {pin.Key} isn't a node of this graph.", ErrorTypes.Argument);
                    if (!places.ContainsKey(node)) throw call.Error($"pin: {pin.Key} has no place to move.", ErrorTypes.Argument);
                    (double x, double y) = Values.Unwrap(pin.Value) switch
                    {
                        ScriptMap at when at.ContainsKey("x") && at.ContainsKey("y") => (Values.ToNumber(at["x"], "x"), Values.ToNumber(at["y"], "y")),
                        List<object> { Count: 2 } pair => (Values.ToNumber(pair[0], "x"), Values.ToNumber(pair[1], "y")),
                        _ => throw call.Error($"pin: {pin.Key} goes at a place such as {{ x: 47, y: 30 }}, not {Values.Describe(pin.Value)}.", ErrorTypes.Argument),
                    };
                    wanted.Add((node, x, y));
                }
                if (wanted.Count == 0) return places;
                var fits = new List<Dictionary<int, (double, double)>>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var turn in Turns)
                {
                    (double tx, double ty) = turn(places[wanted[0].Node].X, places[wanted[0].Node].Y);
                    double dx = wanted[0].X - tx, dy = wanted[0].Y - ty;
                    bool all = wanted.All(w =>
                    {
                        (double px, double py) = turn(places[w.Node].X, places[w.Node].Y);
                        return Math.Abs(px + dx - w.X) < 1e-9 && Math.Abs(py + dy - w.Y) < 1e-9;
                    });
                    if (!all) continue;
                    var moved = places.ToDictionary(p => p.Key, p =>
                    {
                        (double px, double py) = turn(p.Value.X, p.Value.Y);
                        return (px + dx, py + dy);
                    });
                    if (seen.Add(string.Join(";", moved.OrderBy(m => m.Key).Select(m => $"{m.Value.Item1},{m.Value.Item2}")))) fits.Add(moved);
                }
                if (fits.Count == 1) return fits[0];
                if (fits.Count > 1)
                    throw call.Error($"The pins fit {fits.Count} ways of turning and flipping the graph. Pin another node that isn't in a line with the others.", ErrorTypes.Argument);
                foreach (var a in wanted)
                    foreach (var b in wanted)
                    {
                        if (a.Node >= b.Node) continue;
                        double apart = Math.Abs(places[a.Node].X - places[b.Node].X) + Math.Abs(places[a.Node].Y - places[b.Node].Y);
                        double pinned = Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y);
                        if (Math.Abs(apart - pinned) > 1e-9)
                            throw call.Error($"No way of turning or flipping the graph puts every pin in place: {GraphEdge.NodeText(g.Nodes[a.Node])} and {GraphEdge.NodeText(g.Nodes[b.Node])} are {Values.FormatNumber(apart)} apart, but pinned {Values.FormatNumber(pinned)} apart.", ErrorTypes.Value);
                    }
                throw call.Error("No way of turning or flipping the graph puts every pin in place.", ErrorTypes.Value);
            }

            /// <summary>$graph->shapes(Triangle): every group of nodes the drawing fits, once each.</summary>
            public static List<object> Shapes(CallContext call, GraphValue graph, object mask)
            {
                if (Values.Unwrap(mask) is List<object> several && several.Count > 0)
                    return several.SelectMany(m => Shapes(call, graph, m)).ToList();
                GraphValue.Indexed g = graph.Index;
                string kind;
                List<string> names;
                List<(int, int)> links;
                List<int>[] candidates;
                if (Values.Unwrap(mask) is GraphValue pattern)
                {
                    // A graph as the pattern: each of its nodes stands for any node, and its edges must be there.
                    kind = KType.Graph;
                    GraphValue.Indexed pg = pattern.Index;
                    names = pg.Nodes.Select(Values.ToStr).ToList();
                    links = Enumerable.Range(0, pg.Count).SelectMany(a => pg.Out[a].Select(e => (Math.Min(a, e.To), Math.Max(a, e.To)))).Where(l => l.Item1 != l.Item2).Distinct().ToList();
                    candidates = names.Select(_ => Enumerable.Range(0, g.Count).ToList()).ToArray();
                }
                else
                {
                    Drawing drawing = Read(call, mask, "->shapes()");
                    kind = drawing.Kind;
                    // A word written more than once is one node.
                    names = drawing.Words.Select(w => w.Text).Distinct(StringComparer.Ordinal).ToList();
                    List<string> drawn = names;
                    links = drawing.Links.Select(l => (drawn.IndexOf(drawing.Words[l.A].Text), drawn.IndexOf(drawing.Words[l.B].Text))).Where(l => l.Item1 != l.Item2).Distinct().ToList();
                    candidates = new List<int>[names.Count];
                    for (int p = 0; p < names.Count; p++)
                    {
                        if (drawing.Symbols.TryGetValue(names[p], out object meaning))
                        {
                            if (Values.Unwrap(meaning) is SameSymbol) throw call.Error($"{drawing.Kind}'s symbols: same is for the cells of a grid. In a graph each letter is a different node already.", ErrorTypes.Argument);
                            candidates[p] = Enumerable.Range(0, g.Count).Where(i => SymbolMatches(call, meaning, g.Nodes[i])).ToList();
                        }
                        else candidates[p] = Named(g, names[p]) is int exact && exact >= 0 ? new List<int> { exact } : new List<int>();
                    }
                }
                bool Linked(int a, int b) => g.Out[a].Any(e => e.To == b) || g.In[a].Any(e => e.To == b);
                // Place the drawn nodes in an order where each one after the first is linked to one placed before.
                var order = new List<int>();
                var placedSet = new HashSet<int>();
                while (order.Count < names.Count)
                {
                    int next = Enumerable.Range(0, names.Count).Where(p => !placedSet.Contains(p))
                        .OrderByDescending(p => links.Count(l => (l.Item1 == p && placedSet.Contains(l.Item2)) || (l.Item2 == p && placedSet.Contains(l.Item1))))
                        .ThenBy(p => candidates[p].Count).First();
                    order.Add(next);
                    placedSet.Add(next);
                }
                var assigned = Enumerable.Repeat(-1, names.Count).ToArray();
                var used = new bool[g.Count];
                var found = new List<object>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                void Go(int k)
                {
                    if (k == order.Count)
                    {
                        if (!seen.Add(string.Join(",", assigned.OrderBy(i => i)))) return;
                        var nodes = new ScriptMap(StringComparer.Ordinal);
                        for (int p = 0; p < names.Count; p++) nodes[names[p]] = g.Nodes[assigned[p]];
                        found.Add(new ScriptMap(StringComparer.Ordinal) { ["kind"] = kind, ["nodes"] = nodes });
                        return;
                    }
                    int pattern = order[k];
                    foreach (int node in candidates[pattern])
                    {
                        if (used[node]) continue;
                        bool fits = links.All(l =>
                            l.Item1 == pattern ? assigned[l.Item2] < 0 || Linked(node, assigned[l.Item2])
                            : l.Item2 != pattern || assigned[l.Item1] < 0 || Linked(node, assigned[l.Item1]));
                        if (!fits) continue;
                        assigned[pattern] = node;
                        used[node] = true;
                        Go(k + 1);
                        used[node] = false;
                        assigned[pattern] = -1;
                    }
                }
                Go(0);
                return found;
            }
        }
    }
}
