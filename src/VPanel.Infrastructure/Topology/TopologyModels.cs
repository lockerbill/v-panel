using System.Text.Json.Serialization;
using VPanel.Core.Abstractions;

namespace VPanel.Infrastructure.Topology;

[JsonConverter(typeof(JsonStringEnumConverter<TopologyGroupKind>))]
public enum TopologyGroupKind { App, Infra }

[JsonConverter(typeof(JsonStringEnumConverter<TopologyNodeKind>))]
public enum TopologyNodeKind
{
    Service,

    /// <summary>Visitors of the public URL.</summary>
    Internet,

    /// <summary>The reverse proxy of an installation whose infrastructure stack v-panel does not manage.</summary>
    ExternalProxy,
}

/// <summary>Kind of a link, weakest first: a link found in several ways is drawn as the strongest one.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TopologyEdgeKind>))]
public enum TopologyEdgeKind
{
    /// <summary>Start order or namespace sharing declared in compose.</summary>
    DependsOn,

    /// <summary>The configuration of one service names the other one as host.</summary>
    Connects,

    /// <summary>Web traffic for the public URL.</summary>
    Route,
}

/// <summary>Boundary around the services of one compose project.</summary>
public sealed record TopologyGroup(string Id, TopologyGroupKind Kind, string Title, string Subtitle, int? InstanceId = null);

public sealed record TopologyNode(string Id, string? GroupId, TopologyNodeKind Kind, string Name)
{
    public string? Image { get; init; }
    public string? ContainerName { get; init; }
    public string? NetworkMode { get; init; }
    public IReadOnlyList<string> Ports { get; init; } = [];

    /// <summary>Docker names of the networks the service joins, including the shared one added by v-panel on deploy.</summary>
    public IReadOnlyList<string> Networks { get; init; } = [];
    public IReadOnlyList<string> Volumes { get; init; } = [];
    public bool OnSharedNetwork { get; init; }

    /// <summary>False for a shared service the app has no link to (drawn dimmed).</summary>
    public bool Used { get; init; } = true;
    public double X { get; init; }
    public double Y { get; init; }
}

/// <param name="Reasons">Why the link exists, e.g. "depends_on (service_healthy)" or "DATABASE_URL". Names only, never values.</param>
/// <param name="Pending">Web route that is not live (template, not deployed yet, or still served by a hand-written site).</param>
/// <param name="Warning">Why the link cannot work at runtime, if so.</param>
public sealed record TopologyEdge(string From, string To, TopologyEdgeKind Kind, IReadOnlyList<string> Reasons, string? Label = null,
    bool Pending = false, string? Warning = null);

public sealed record TopologyGraph(IReadOnlyList<TopologyGroup> Groups, IReadOnlyList<TopologyNode> Nodes, IReadOnlyList<TopologyEdge> Edges)
{
    /// <summary>Compose errors of the app itself; the diagram shows what could still be read.</summary>
    public IReadOnlyList<ValidationIssue> Issues { get; init; } = [];
    public TopologyNode? Node(string id) => Nodes.FirstOrDefault(n => n.Id == id);
}

[JsonConverter(typeof(JsonStringEnumConverter<TopologyTone>))]
public enum TopologyTone { Unknown, Idle, Ok, Warn, Bad }

/// <summary>Runtime state of the containers of one service.</summary>
public sealed record TopologyState(TopologyTone Tone, string Text, IReadOnlyList<string> Containers);

/// <summary>What the diagram component draws: the graph and, where known, the state per node id.</summary>
public sealed record TopologyView(TopologyGraph Graph, IReadOnlyDictionary<string, TopologyState> States);
