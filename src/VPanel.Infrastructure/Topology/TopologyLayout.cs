namespace VPanel.Infrastructure.Topology;

/// <summary>
/// Pure function placing the nodes: Internet, shared infrastructure and app from left to right, each boundary laid out in columns
/// following its links. The sizes are shared with ServiceTopology.razor.js, which draws the nodes and boundaries.
/// </summary>
public static class TopologyLayout
{
    public const double NodeWidth = 204, NodeHeight = 78;

    /// <summary>Space between a boundary and its nodes; the header holds the title.</summary>
    public const double GroupPadding = 28, GroupHeader = 44;
    private const double ColumnGap = 64, RowGap = 34, GroupGap = 96;
    private const int MaxPerColumn = 6;

    public static TopologyGraph Apply(TopologyGraph graph)
    {
        var positions = new Dictionary<string, (double X, double Y)>(StringComparer.Ordinal);
        double x = 0;

        // Nodes outside any boundary (Internet, unmanaged proxy): one column each, on the first row.
        foreach (var node in graph.Nodes.Where(n => n.GroupId is null))
        {
            positions[node.Id] = (x, 0);
            x += NodeWidth + GroupGap;
        }
        foreach (var group in graph.Groups)
        {
            var nodes = graph.Nodes.Where(n => n.GroupId == group.Id).ToList();
            foreach (var column in Columns(nodes, graph.Edges))
            {
                for (var row = 0; row < column.Count; row++) positions[column[row].Id] = (x, row * (NodeHeight + RowGap));
                x += NodeWidth + ColumnGap;
            }
            x += GroupGap - ColumnGap + 2 * GroupPadding;
        }
        return graph with { Nodes = graph.Nodes.Select(n => n with { X = positions[n.Id].X, Y = positions[n.Id].Y }).ToList() };
    }

    private static List<List<TopologyNode>> Columns(List<TopologyNode> nodes, IReadOnlyList<TopologyEdge> allEdges)
    {
        if (nodes.Count == 0) return [];
        var ids = nodes.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var next = allEdges.Where(e => ids.Contains(e.From) && ids.Contains(e.To)).ToLookup(e => e.From, e => e.To);
        var depth = Depths(nodes, next);

        // Services linked to nothing in their boundary go to its last column.
        var connected = next.SelectMany(g => g.Append(g.Key)).ToHashSet(StringComparer.Ordinal);
        var last = depth.Values.Max();
        foreach (var n in nodes.Where(n => !connected.Contains(n.Id))) depth[n.Id] = last;

        // Services carrying the web route lead their column, so the route runs along the top; dimmed ones come last.
        var routed = allEdges.Where(e => e.Kind == TopologyEdgeKind.Route).SelectMany(e => new[] { e.From, e.To }).ToHashSet(StringComparer.Ordinal);
        var row = new Dictionary<string, double>(StringComparer.Ordinal);
        var columns = new List<List<TopologyNode>>();
        foreach (var layer in nodes.GroupBy(n => depth[n.Id]).OrderBy(g => g.Key))
        {
            var ordered = layer.OrderBy(n => routed.Contains(n.Id) ? 0 : n.Used ? 1 : 2)
                .ThenBy(n => row.Where(r => next[r.Key].Contains(n.Id)).Select(r => r.Value).DefaultIfEmpty(double.MaxValue).Average())
                .ToList();
            for (var i = 0; i < ordered.Count; i++) row[ordered[i].Id] = i;
            columns.AddRange(ordered.Chunk(MaxPerColumn).Select(c => c.ToList()));
        }
        return columns;
    }

    /// <summary>Longest path from a service nothing points to; links closing a cycle are ignored.</summary>
    private static Dictionary<string, int> Depths(List<TopologyNode> nodes, ILookup<string, string> next)
    {
        var order = new List<string>(); // reverse topological
        var state = new Dictionary<string, bool>(StringComparer.Ordinal); // false = being visited, true = done
        var forward = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var n in nodes) Visit(n.Id);

        var depth = nodes.ToDictionary(n => n.Id, _ => 0, StringComparer.Ordinal);
        foreach (var id in Enumerable.Reverse(order))
            foreach (var to in forward[id]) depth[to] = Math.Max(depth[to], depth[id] + 1);
        return depth;

        void Visit(string id)
        {
            if (state.ContainsKey(id)) return;
            state[id] = false;
            forward[id] = [];
            foreach (var to in next[id])
            {
                if (state.TryGetValue(to, out var done) && !done) continue;
                forward[id].Add(to);
                Visit(to);
            }
            state[id] = true;
            order.Add(id);
        }
    }
}
