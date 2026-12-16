namespace Fx.ControlKit.Charts;

/// <summary>Columns, order and positions of a flow diagram, in px. A link that returns to an earlier node is left out and listed, so the
/// caller can draw it into a second node.</summary>
internal static class FlowLayout
{
    /// <summary>The amount is finite and above zero.</summary>
    internal readonly record struct Link(int Source, int Target, double Value);

    /// <summary>Index is the link's place in the input. SourceY and TargetY are its upper edge at each node, in px from the top of the
    /// plot.</summary>
    internal readonly record struct PlacedLink(int Index, int Source, int Target, double Value, double Width, double SourceY, double TargetY);

    internal sealed class Result
    {
        /// <summary>At least 2 when a link is drawn, else 0.</summary>
        public int Columns { get; init; }
        /// <summary>-1 for a node that no drawn link touches.</summary>
        public required int[] Column { get; init; }
        public required double[] Top { get; init; }
        public required double[] Size { get; init; }
        /// <summary>Drawn incoming links, held at double.MaxValue where the sum overflows.</summary>
        public required double[] In { get; init; }
        /// <summary>As <see cref="In"/>, for outgoing links.</summary>
        public required double[] Out { get; init; }
        /// <summary>The larger of <see cref="In"/> and <see cref="Out"/>.</summary>
        public required double[] Total { get; init; }
        /// <summary>The largest drawn amount, or 1.</summary>
        public double Unit { get; init; } = 1;
        /// <summary>Incoming links in <see cref="Unit"/>s, for shares of a sum that overflows.</summary>
        public required double[] InUnits { get; init; }
        /// <summary>As <see cref="InUnits"/>, for outgoing links.</summary>
        public required double[] OutUnits { get; init; }
        /// <summary>Top to bottom.</summary>
        public required IReadOnlyList<int>[] Order { get; init; }
        /// <summary>In input order.</summary>
        public required IReadOnlyList<PlacedLink> Links { get; init; }
        /// <summary>Links left out because they loop on one node or close a cycle.</summary>
        public required IReadOnlyList<int> Cycles { get; init; }
        /// <summary>Links left out because the fixed columns leave them no room to run left to right.</summary>
        public required IReadOnlyList<int> Backward { get; init; }
        /// <summary>More than requested when the nodes need more room.</summary>
        public double Height { get; init; }
    }

    private const int Sweeps = 8;

    /// <summary>The default of d3-sankey.</summary>
    private const int Relaxations = 6;

    /// <summary>Without fixed columns the input order decides which link of a cycle is left out. A fixed column below 0 reads as
    /// 0.</summary>
    public static Result Compute(int nodeCount, IReadOnlyList<int?>? fixedColumns, IReadOnlyList<Link> links, FlowNodeAlignment alignment,
        FlowNodeOrder order, double height, double gap, double minLinkWidth)
    {
        int n = nodeCount;

        // Fixed columns
        var fixedAt = FixedColumns(n, fixedColumns);

        // Links without cycles
        var (kept, cycles) = InDataOrder(n, links);

        // Columns
        var placed = Place(n, links, kept, fixedAt, alignment, fit: false);
        var backward = new List<int>();
        if (placed.AnyFixed)
        {
            // The fixed columns can make room for a link left out above, so the links are chosen again in three ways. A later choice wins
            // only when it has no fewer links and no fewer nodes.
            var drawn = kept.Where(i => placed.Col[links[i].Target] > placed.Col[links[i].Source]).ToList();
            var byData = Enumerable.Range(0, links.Count).ToList();
            var byAmount = byData.OrderByDescending(i => links[i].Value).ThenBy(i => i).ToList();
            var fromDrawn = Fill(n, links, fixedAt, drawn, byData);
            var inData = Fill(n, links, fixedAt, new List<int>(), byData);
            var fromAmount = Fill(n, links, fixedAt, new List<int>(), byAmount);
            var chosen = Better(links, Better(links, fromDrawn, inData), fromAmount);
            if (chosen.SequenceEqual(drawn))
            {
                // Same links, same columns
                if (drawn.Count < kept.Count) placed = placed with { Adjacency = Adjacency(n, links, drawn) };
            }
            else
            {
                // This placement can stall where a fixed column leaves too little room. The fitted one keeps every node within that room.
                placed = Place(n, links, chosen, fixedAt, alignment, fit: false);
                if (chosen.Exists(i => placed.Col[links[i].Target] <= placed.Col[links[i].Source]))
                    placed = Place(n, links, chosen, fixedAt, alignment, fit: true);
            }
            kept = chosen;
            (cycles, backward) = LeftOut(n, links, fixedAt, kept, placed.Adjacency.Out);
        }
        var col = placed.Col;
        var (inLinks, outLinks, active) = placed.Adjacency;
        var used = Enumerable.Range(0, n).Where(v => active[v]).Select(v => col[v]).Distinct().OrderBy(c => c).ToList();
        var columnOf = new Dictionary<int, int>();
        for (int c = 0; c < used.Count; c++) columnOf[used[c]] = c;
        int columns = used.Count;
        for (int v = 0; v < n; v++) col[v] = active[v] ? columnOf[col[v]] : -1;

        // Totals
        double largest = kept.Count == 0 ? 1 : kept.Max(i => links[i].Value);
        double Scaled(int i) => links[i].Value / largest;
        var inSum = new double[n];
        var outSum = new double[n];
        var inScaled = new double[n];
        var outScaled = new double[n];
        foreach (var i in kept)
        {
            var link = links[i];
            outSum[link.Source] += link.Value; inSum[link.Target] += link.Value;
            outScaled[link.Source] += Scaled(i); inScaled[link.Target] += Scaled(i);
        }
        // Held at the largest double, so a label never reads infinity.
        var total = new double[n];
        var weight = new double[n];
        for (int v = 0; v < n; v++)
        {
            inSum[v] = Math.Min(inSum[v], double.MaxValue);
            outSum[v] = Math.Min(outSum[v], double.MaxValue);
            total[v] = Math.Max(inSum[v], outSum[v]);
            weight[v] = Math.Max(inScaled[v], outScaled[v]);
        }

        // Order
        var lists = new List<int>[columns];
        for (int c = 0; c < columns; c++) lists[c] = new List<int>();
        for (int v = 0; v < n; v++) if (active[v]) lists[col[v]].Add(v);
        if (order == FlowNodeOrder.Descending)
        {
            for (int c = 0; c < columns; c++) lists[c] = lists[c].OrderByDescending(v => weight[v]).ThenBy(v => v).ToList();
        }
        else if (order == FlowNodeOrder.Auto && columns > 1)
        {
            lists = Sweep(lists, links, kept, inLinks, outLinks, col, weight, Scaled);
        }

        // Scale and height
        double minWidth = minLinkWidth;
        double LinkWidth(int i, double ky) => Math.Max(ky * Scaled(i), minWidth);
        double NodeSize(int v, double ky)
        {
            double inside = 0, outside = 0;
            foreach (var i in inLinks[v]) inside += LinkWidth(i, ky);
            foreach (var i in outLinks[v]) outside += LinkWidth(i, ky);
            return Math.Max(Math.Max(ky * weight[v], 1), Math.Max(inside, outside));
        }
        double ColumnNeed(int c, double ky) => lists[c].Sum(v => NodeSize(v, ky)) + Math.Max(0, lists[c].Count - 1) * gap;
        double plotHeight = height;
        for (int c = 0; c < columns; c++) plotHeight = Math.Max(plotHeight, ColumnNeed(c, 0) + 4 * lists[c].Count);
        double kyHigh = double.PositiveInfinity;
        for (int c = 0; c < columns; c++)
        {
            double sum = lists[c].Sum(v => weight[v]);
            if (sum > 0) kyHigh = Math.Min(kyHigh, (plotHeight - Math.Max(0, lists[c].Count - 1) * gap) / sum);
        }
        if (!double.IsFinite(kyHigh) || kyHigh < 0) kyHigh = 0;
        bool Fits(double ky) => Enumerable.Range(0, columns).All(c => ColumnNeed(c, ky) <= plotHeight + 1e-9);
        double scale = kyHigh;
        if (!Fits(scale))
        {
            double lo = 0, hi = kyHigh;
            for (int step = 0; step < 60; step++)
            {
                double mid = (lo + hi) / 2;
                if (Fits(mid)) lo = mid; else hi = mid;
            }
            scale = lo;
        }
        var size = new double[n];
        var top = new double[n];
        var width = new double[links.Count];
        foreach (var i in kept) width[i] = LinkWidth(i, scale);
        for (int v = 0; v < n; v++) if (active[v]) size[v] = NodeSize(v, scale);

        // Positions
        for (int c = 0; c < columns; c++)
        {
            double y = (plotHeight - ColumnNeed(c, scale)) / 2;
            foreach (var v in lists[c]) { top[v] = y; y += size[v] + gap; }
        }
        var sourceY = new double[links.Count];
        var targetY = new double[links.Count];
        void Offsets()
        {
            for (int v = 0; v < n; v++)
            {
                if (!active[v]) continue;
                double y = top[v];
                foreach (var i in outLinks[v].OrderBy(i => Center(links[i].Target)).ThenBy(i => i)) { sourceY[i] = y; y += width[i]; }
                y = top[v];
                foreach (var i in inLinks[v].OrderBy(i => Center(links[i].Source)).ThenBy(i => i)) { targetY[i] = y; y += width[i]; }
            }
        }
        double Center(int v) => top[v] + size[v] / 2;
        void Resolve(IReadOnlyList<int> nodes, double alpha)
        {
            if (nodes.Count == 0) return;
            int middle = nodes.Count >> 1;
            int subject = nodes[middle];
            Up(nodes, top[subject] - gap, middle - 1, alpha);
            Down(nodes, top[subject] + size[subject] + gap, middle + 1, alpha);
            Up(nodes, plotHeight, nodes.Count - 1, alpha);
            Down(nodes, 0, 0, alpha);
        }
        void Down(IReadOnlyList<int> nodes, double y, int from, double alpha)
        {
            for (int k = from; k < nodes.Count; k++)
            {
                int v = nodes[k];
                double dy = (y - top[v]) * alpha;
                if (dy > 1e-6) top[v] += dy;
                y = top[v] + size[v] + gap;
            }
        }
        void Up(IReadOnlyList<int> nodes, double y, int from, double alpha)
        {
            for (int k = from; k >= 0; k--)
            {
                int v = nodes[k];
                double dy = (top[v] + size[v] - y) * alpha;
                if (dy > 1e-6) top[v] -= dy;
                y = top[v] - gap;
            }
        }
        Offsets();
        for (int pass = 0; pass < Relaxations; pass++)
        {
            double alpha = Math.Pow(0.99, pass), beta = Math.Max(1 - alpha, (pass + 1.0) / Relaxations);
            for (int c = columns - 2; c >= 0; c--)
            {
                foreach (var v in lists[c])
                {
                    double y = 0, w = 0;
                    foreach (var i in outLinks[v])
                    {
                        double k = Scaled(i) * (col[links[i].Target] - col[v]);
                        y += (targetY[i] - (sourceY[i] - top[v])) * k;
                        w += k;
                    }
                    if (w > 0) top[v] += (y / w - top[v]) * alpha;
                }
                Resolve(lists[c], beta);
                Offsets();
            }
            for (int c = 1; c < columns; c++)
            {
                foreach (var v in lists[c])
                {
                    double y = 0, w = 0;
                    foreach (var i in inLinks[v])
                    {
                        double k = Scaled(i) * (col[v] - col[links[i].Source]);
                        y += (sourceY[i] - (targetY[i] - top[v])) * k;
                        w += k;
                    }
                    if (w > 0) top[v] += (y / w - top[v]) * alpha;
                }
                Resolve(lists[c], beta);
                Offsets();
            }
        }
        // Again in full, so nothing overlaps or leaves the plot
        for (int c = 0; c < columns; c++)
        {
            Down(lists[c], 0, 0, 1);
            Up(lists[c], plotHeight, lists[c].Count - 1, 1);
            Down(lists[c], 0, 0, 1);
            foreach (var v in lists[c]) top[v] = Math.Clamp(Math.Round(top[v], 9), 0, Math.Max(0, plotHeight - size[v])) + 0.0;
        }
        Offsets();

        return new Result
        {
            Columns = columns,
            Column = col,
            Top = top,
            Size = size,
            In = inSum,
            Out = outSum,
            Total = total,
            Unit = largest,
            InUnits = inScaled,
            OutUnits = outScaled,
            Order = lists.Select(list => (IReadOnlyList<int>)list).ToArray(),
            Links = kept.Select(i => new PlacedLink(i, links[i].Source, links[i].Target, links[i].Value, width[i], sourceY[i], targetY[i])).ToList(),
            Cycles = cycles,
            Backward = backward,
            Height = plotHeight,
        };
    }

    /// <summary>Columns and neighbors for one set of links, before empty columns are closed up.</summary>
    private sealed record Placement(int[] Col, (List<int>[] In, List<int>[] Out, bool[] Active) Adjacency, bool AnyFixed);

    /// <summary>Leaves out a self-loop, and a link whose target already reaches its source.</summary>
    private static (List<int> Kept, List<int> Cycles) InDataOrder(int n, IReadOnlyList<Link> links)
    {
        var reach = new List<int>[n];
        for (int v = 0; v < n; v++) reach[v] = new List<int>();
        var mark = new int[n];
        int stamp = 0;
        bool Reaches(int from, int to)
        {
            stamp++;
            var stack = new Stack<int>();
            stack.Push(from);
            mark[from] = stamp;
            while (stack.Count > 0)
            {
                int v = stack.Pop();
                if (v == to) return true;
                foreach (var w in reach[v])
                {
                    if (mark[w] == stamp) continue;
                    mark[w] = stamp;
                    stack.Push(w);
                }
            }
            return false;
        }
        var kept = new List<int>();
        var cycles = new List<int>();
        for (int i = 0; i < links.Count; i++)
        {
            var link = links[i];
            if (link.Source == link.Target || Reaches(link.Target, link.Source)) { cycles.Add(i); continue; }
            kept.Add(i);
            reach[link.Source].Add(link.Target);
        }
        return (kept, cycles);
    }

    /// <summary>The links must form no cycle. With <paramref name="fit"/> no node passes the room that the fixed columns leave, so every
    /// link that fits runs left to right.</summary>
    private static Placement Place(int n, IReadOnlyList<Link> links, List<int> kept, int[] fixedAt, FlowNodeAlignment alignment, bool fit)
    {
        var col = new int[n];
        var isFixed = new bool[n];
        var (inLinks, outLinks, active) = Adjacency(n, links, kept);
        var topo = Topological(n, links, inLinks, outLinks, active);
        var depth = new int[n];
        foreach (var v in topo)
            foreach (var i in outLinks[v]) depth[links[i].Target] = Math.Max(depth[links[i].Target], depth[v] + 1);
        var rise = new int[n];
        for (int k = topo.Count - 1; k >= 0; k--)
        {
            int v = topo[k];
            foreach (var i in outLinks[v]) rise[v] = Math.Max(rise[v], rise[links[i].Target] + 1);
        }
        int maxDepth = topo.Count == 0 ? 0 : topo.Max(v => depth[v]);
        bool anyFixed = false;
        foreach (var v in topo)
        {
            col[v] = alignment switch
            {
                FlowNodeAlignment.Left => depth[v],
                FlowNodeAlignment.Right => maxDepth - rise[v],
                FlowNodeAlignment.Center => inLinks[v].Count > 0 ? depth[v]
                    : outLinks[v].Count > 0 ? outLinks[v].Min(i => depth[links[i].Target]) - 1 : depth[v],
                _ => outLinks[v].Count == 0 ? maxDepth : depth[v],
            };
            if (fixedAt[v] >= 0)
            {
                col[v] = fixedAt[v];
                isFixed[v] = true;
                anyFixed = true;
            }
        }
        if (anyFixed)
        {
            // The rightmost column each node can take
            int[]? room = null;
            if (fit)
            {
                room = new int[n];
                for (int k = topo.Count - 1; k >= 0; k--)
                {
                    int v = topo[k];
                    room[v] = isFixed[v] ? col[v] : int.MaxValue;
                    if (isFixed[v]) continue;
                    foreach (var i in outLinks[v])
                        if (room[links[i].Target] != int.MaxValue) room[v] = Math.Min(room[v], room[links[i].Target] - 1);
                }
            }
            foreach (var v in topo)
            {
                if (isFixed[v]) continue;
                foreach (var i in inLinks[v]) col[v] = Math.Max(col[v], col[links[i].Source] + 1);
                if (room is not null) col[v] = Math.Min(col[v], room[v]);
            }
            for (int k = topo.Count - 1; k >= 0; k--)
            {
                int v = topo[k];
                if (isFixed[v] || outLinks[v].Count == 0) continue;
                int limit = outLinks[v].Min(i => col[links[i].Target]) - 1;
                int lower = inLinks[v].Count == 0 ? 0 : inLinks[v].Max(i => col[links[i].Source] + 1);
                if (col[v] > limit && limit >= lower) col[v] = limit;
            }
        }
        return new Placement(col, (inLinks, outLinks, active), anyFixed);
    }

    /// <summary>Adds each link of <paramref name="order"/> that still runs left to right. One that does not fit never fits later, as more
    /// links only push columns right.</summary>
    private static List<int> Fill(int n, IReadOnlyList<Link> links, int[] fixedAt, List<int> start, List<int> order)
    {
        var outOf = new List<int>[n];
        var into = new List<int>[n];
        for (int v = 0; v < n; v++) { outOf[v] = new List<int>(); into[v] = new List<int>(); }
        var taken = new bool[links.Count];
        foreach (var i in start)
        {
            taken[i] = true;
            outOf[links[i].Source].Add(i);
            into[links[i].Target].Add(i);
        }
        // The lowest column each node can take
        var lowest = new int[n];
        var waiting = new int[n];
        var ready = new Queue<int>();
        for (int v = 0; v < n; v++)
        {
            lowest[v] = Math.Max(fixedAt[v], 0);
            waiting[v] = into[v].Count;
            if (waiting[v] == 0) ready.Enqueue(v);
        }
        while (ready.TryDequeue(out var v))
        {
            foreach (var i in outOf[v])
            {
                int t = links[i].Target;
                lowest[t] = Math.Max(lowest[t], lowest[v] + 1);
                if (--waiting[t] == 0) ready.Enqueue(t);
            }
        }
        var seen = new int[n];
        var raised = new int[n];
        int stamp = 0;
        var reached = new List<int>();
        var stack = new Stack<(int Node, int Next)>();
        bool Fits(int s, int t)
        {
            if (s == t) return false;
            // The nodes t leads to. s among them closes a cycle.
            stamp++;
            reached.Clear();
            seen[t] = stamp;
            stack.Push((t, 0));
            while (stack.Count > 0)
            {
                var (v, next) = stack.Pop();
                if (next == outOf[v].Count) { reached.Add(v); continue; }
                stack.Push((v, next + 1));
                int w = links[outOf[v][next]].Target;
                if (seen[w] == stamp) continue;
                if (w == s) { stack.Clear(); return false; }
                seen[w] = stamp;
                stack.Push((w, 0));
            }
            // A fixed node pushed past its column does not fit.
            for (int k = reached.Count - 1; k >= 0; k--)
            {
                int v = reached[k];
                int low = v == t ? Math.Max(lowest[v], lowest[s] + 1) : lowest[v];
                foreach (var i in into[v])
                    if (seen[links[i].Source] == stamp) low = Math.Max(low, raised[links[i].Source] + 1);
                if (fixedAt[v] >= 0 && low > fixedAt[v]) return false;
                raised[v] = low;
            }
            foreach (var v in reached) lowest[v] = raised[v];
            return true;
        }
        foreach (var i in order)
        {
            if (taken[i] || !Fits(links[i].Source, links[i].Target)) continue;
            taken[i] = true;
            outOf[links[i].Source].Add(i);
            into[links[i].Target].Add(i);
        }
        var result = new List<int>();
        for (int i = 0; i < links.Count; i++) if (taken[i]) result.Add(i);
        return result;
    }

    /// <summary>The other choice when it has no fewer links and nodes, and more links, nodes or amount.</summary>
    private static List<int> Better(IReadOnlyList<Link> links, List<int> current, List<int> other)
    {
        int Nodes(List<int> set) => set.SelectMany(i => new[] { links[i].Source, links[i].Target }).Distinct().Count();
        int nodesNow = Nodes(current), nodesOther = Nodes(other);
        if (other.Count < current.Count || nodesOther < nodesNow) return current;
        if (other.Count > current.Count || nodesOther > nodesNow) return other;
        double largest = links.Max(l => l.Value);
        double now = current.Sum(i => links[i].Value / largest), then = other.Sum(i => links[i].Value / largest);
        return then > now ? other : current;
    }

    /// <summary>A link between two fixed nodes that does not run right is backward. Of the rest, one that closes a cycle with the kept
    /// links is a cycle, the others are backward.</summary>
    private static (List<int> Cycles, List<int> Backward) LeftOut(int n, IReadOnlyList<Link> links, int[] fixedAt, List<int> kept,
        List<int>[] outLinks)
    {
        var isKept = new bool[links.Count];
        foreach (var i in kept) isKept[i] = true;
        var mark = new int[n];
        int stamp = 0;
        bool Reaches(int from, int to)
        {
            stamp++;
            var stack = new Stack<int>();
            stack.Push(from);
            mark[from] = stamp;
            while (stack.Count > 0)
            {
                int v = stack.Pop();
                if (v == to) return true;
                foreach (var i in outLinks[v])
                {
                    int w = links[i].Target;
                    if (mark[w] == stamp) continue;
                    mark[w] = stamp;
                    stack.Push(w);
                }
            }
            return false;
        }
        var cycles = new List<int>();
        var backward = new List<int>();
        for (int i = 0; i < links.Count; i++)
        {
            if (isKept[i]) continue;
            int s = links[i].Source, t = links[i].Target;
            if (s != t && fixedAt[s] >= 0 && fixedAt[t] >= 0 && fixedAt[t] <= fixedAt[s]) backward.Add(i);
            else if (s == t || Reaches(t, s)) cycles.Add(i);
            else backward.Add(i);
        }
        return (cycles, backward);
    }

    /// <summary>-1 for none. Gaps wider than the node count plus 2 are narrowed, which keeps column numbers from overflowing and draws the
    /// same.</summary>
    private static int[] FixedColumns(int n, IReadOnlyList<int?>? given)
    {
        var at = new int[n];
        Array.Fill(at, -1);
        if (given is null) return at;
        var columns = new SortedSet<int>();
        for (int v = 0; v < n && v < given.Count; v++)
            if (given[v] is { } column) columns.Add(Math.Max(0, column));
        if (columns.Count == 0) return at;
        long gapCap = Math.Max(1, Math.Min(n + 2L, (int.MaxValue / 4) / columns.Count));
        var narrowed = new Dictionary<int, int>();
        long previous = 0, placed = 0;
        foreach (var column in columns)
        {
            placed += Math.Min(column - previous, gapCap);
            previous = column;
            narrowed[column] = (int)placed;
        }
        for (int v = 0; v < n && v < given.Count; v++)
            if (given[v] is { } column) at[v] = narrowed[Math.Max(0, column)];
        return at;
    }

    private static (List<int>[] In, List<int>[] Out, bool[] Active) Adjacency(int n, IReadOnlyList<Link> links, List<int> kept)
    {
        var inLinks = new List<int>[n];
        var outLinks = new List<int>[n];
        var active = new bool[n];
        for (int v = 0; v < n; v++) { inLinks[v] = new List<int>(); outLinks[v] = new List<int>(); }
        foreach (var i in kept)
        {
            outLinks[links[i].Source].Add(i);
            inLinks[links[i].Target].Add(i);
            active[links[i].Source] = active[links[i].Target] = true;
        }
        return (inLinks, outLinks, active);
    }

    /// <summary>Every source before its target, the lowest index first.</summary>
    private static List<int> Topological(int n, IReadOnlyList<Link> links, List<int>[] inLinks, List<int>[] outLinks, bool[] active)
    {
        var remaining = new int[n];
        var ready = new PriorityQueue<int, int>();
        for (int v = 0; v < n; v++)
        {
            if (!active[v]) continue;
            remaining[v] = inLinks[v].Count;
            if (remaining[v] == 0) ready.Enqueue(v, v);
        }
        var topo = new List<int>();
        while (ready.TryDequeue(out var v, out _))
        {
            topo.Add(v);
            foreach (var i in outLinks[v])
                if (--remaining[links[i].Target] == 0) ready.Enqueue(links[i].Target, links[i].Target);
        }
        return topo;
    }

    /// <summary>Sorts each column by the mean position of the nodes its links lead to, again and again, and returns the order with the
    /// fewest weighted crossings.</summary>
    private static List<int>[] Sweep(List<int>[] lists, IReadOnlyList<Link> links, List<int> kept, List<int>[] inLinks, List<int>[] outLinks,
        int[] col, double[] weight, Func<int, double> scaled)
    {
        int columns = lists.Length;
        var position = new double[col.Length];
        void Place(List<int> nodes)
        {
            double sum = nodes.Sum(v => weight[v]), y = 0;
            foreach (var v in nodes)
            {
                position[v] = sum > 0 ? (y + weight[v] / 2) / sum : 0.5;
                y += weight[v];
            }
        }
        foreach (var list in lists) Place(list);
        // Only links between the same two columns are compared for crossings.
        var groups = kept.GroupBy(i => (col[links[i].Source], col[links[i].Target])).Select(g => g.ToArray()).ToList();
        var rank = new int[col.Length];
        double Crossings(List<int>[] state)
        {
            foreach (var list in state)
                for (int k = 0; k < list.Count; k++) rank[list[k]] = k;
            double score = 0;
            foreach (var group in groups)
            {
                for (int a = 0; a < group.Length; a++)
                {
                    var la = links[group[a]];
                    for (int b = a + 1; b < group.Length; b++)
                    {
                        var lb = links[group[b]];
                        if ((rank[la.Source] - rank[lb.Source]) * (rank[la.Target] - rank[lb.Target]) < 0)
                            score += Math.Min(scaled(group[a]), scaled(group[b]));
                    }
                }
            }
            return score;
        }
        // Every pair is compared, so past four million pairs the last order is taken unscored.
        bool scored = groups.Sum(g => (long)g.Length * g.Length) <= 4_000_000;
        var best = lists.Select(list => list.ToList()).ToArray();
        double bestScore = scored ? Crossings(best) : double.PositiveInfinity;
        for (int sweep = 0; sweep < Sweeps && bestScore > 0; sweep++)
        {
            bool rightward = sweep % 2 == 0;
            for (int step = 0; step < columns - 1; step++)
            {
                int c = rightward ? step + 1 : columns - 2 - step;
                var center = new Dictionary<int, double>();
                foreach (var v in lists[c])
                {
                    double y = 0, w = 0;
                    foreach (var i in rightward ? inLinks[v] : outLinks[v])
                    {
                        int other = rightward ? links[i].Source : links[i].Target;
                        y += scaled(i) * position[other];
                        w += scaled(i);
                    }
                    center[v] = w > 0 ? y / w : position[v];
                }
                lists[c] = lists[c].OrderBy(v => center[v]).ToList();
                Place(lists[c]);
            }
            if (!scored) continue;
            double score = Crossings(lists);
            if (score < bestScore - 1e-12)
            {
                bestScore = score;
                best = lists.Select(list => list.ToList()).ToArray();
            }
        }
        return scored ? best : lists;
    }
}
