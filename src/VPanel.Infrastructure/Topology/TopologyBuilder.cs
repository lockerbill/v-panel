using VPanel.Core.Configuration;
using VPanel.Core.Domain;
using VPanel.Core.Utilities;
using VPanel.Infrastructure.Deployments;
using VPanel.Infrastructure.Docker;

namespace VPanel.Infrastructure.Topology;

/// <summary>
/// Pure function: instance + shared infrastructure → graph of services and their relations. Links are only drawn when something
/// in the configuration proves them; being on the same network is not enough.
/// </summary>
public static class TopologyBuilder
{
    public const string InternetId = "internet";
    public const string ExternalProxyId = "proxy";

    public static string AppNodeId(string service) => "app:" + service;
    public static string InfraNodeId(string service) => "infra:" + service;

    /// <summary>One compose project with everything needed to resolve hostnames in it.</summary>
    private sealed class Stack
    {
        public required AppInstance Instance { get; init; }
        public required ComposeAnalysis Analysis { get; init; }
        public required TopologyGroup Group { get; init; }
        public required IReadOnlyList<StackMember> Members { get; init; }
        public StackMember? Find(string? service) => Members.FirstOrDefault(m => m.Service.Name == service);
    }

    private sealed record StackMember(string Id, ComposeServiceInfo Service, string? Image, IReadOnlySet<string> Names, IReadOnlyList<string> Networks,
        IReadOnlyList<(string Reason, IReadOnlySet<string> Hosts)> References);

    /// <param name="infra">Instance of the shared infrastructure, or null when v-panel manages none (or <paramref name="instance"/> is it).</param>
    /// <param name="isTemplate">Diagram of an app template: the route is shown as it would be once an instance has a public URL.</param>
    public static TopologyGraph Build(AppInstance instance, AppInstance? infra, PanelSettings settings, bool isTemplate = false)
    {
        var isInfra = instance.App?.IsSystem == true;
        var main = Load(instance, settings, isInfra, isTemplate);
        var shared = isInfra ? main : infra is null ? null : Load(infra, settings, true, false);
        var stacks = shared is null || shared == main ? new[] { main } : [shared, main];
        var links = new LinkSet();

        foreach (var stack in stacks) AddDeclaredLinks(stack, links);
        AddReferences(main, isInfra ? null : shared, links);
        if (shared is not null && shared != main) AddReferences(shared, null, links);
        var extra = AddRoute(main, shared, settings, isInfra, isTemplate, links);

        var edges = links.ToEdges();
        var used = UsedInfra(edges, isInfra);
        var nodes = extra.Concat(stacks.SelectMany(s => s.Members.Select(m => ToNode(s, m, settings, isInfra || s == main || used.Contains(m.Id))))).ToList();
        var graph = new TopologyGraph([.. stacks.Where(s => s.Members.Count > 0).Select(s => s.Group)], nodes, edges)
        {
            // Expanded merge keys have no position in the file.
            Issues = main.Analysis.Issues.Where(i => !i.IsWarning).Select(i => i.Line is 0 ? i with { Line = null, Column = null } : i).ToList(),
        };
        return TopologyLayout.Apply(graph);
    }

    // ---- stacks ---------------------------------------------------------------------------------------------------

    private static Stack Load(AppInstance instance, PanelSettings settings, bool isInfra, bool isTemplate)
    {
        var rendered = ComposeRenderer.Render(instance, settings);
        var analysis = ComposeAnalyzer.Analyze(rendered.Compose, rendered.EnvValues, resolveMerges: true);
        var managed = ComposeRenderer.ManagedVariables(instance, settings);
        var dotEnv = rendered.EnvValues.Where(v => !managed.ContainsKey(v.Key)).ToList();

        var members = analysis.Services.Select(s =>
        {
            var overridden = rendered.ProxyAlias is not null && s.Name == instance.EffectiveProxyService;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { s.Name, $"{instance.ProjectName}-{s.Name}-1" };
            if (s.ContainerName is not null) names.Add(s.ContainerName);
            names.UnionWith(s.Networks.SelectMany(n => n.Aliases));
            if (overridden) names.Add(rendered.ProxyAlias!);

            var networks = NetworksOf(s, analysis, instance.ProjectName).ToList();
            if (overridden && !networks.Contains(settings.SharedNetwork)) networks.Add(settings.SharedNetwork);

            // environment: wins over env_file: for the same variable.
            var variables = s.UsesEnvFile ? s.Environment.Concat(dotEnv.Where(d => s.Environment.All(e => e.Key != d.Key))) : s.Environment;
            var references = variables.Select(v => (v.Key, HostReferenceFinder.InVariable(v.Key, v.Value)))
                .Append(("command", HostReferenceFinder.InText(string.Join(' ', s.Command))))
                .Where(r => r.Item2.Count > 0).ToList();
            var image = s.Image is null ? null : ComposeAnalyzer.Interpolate(s.Image, rendered.EnvValues);
            return new StackMember(isInfra ? InfraNodeId(s.Name) : AppNodeId(s.Name), s, image, names, networks, references);
        }).ToList();

        return new Stack
        {
            Instance = instance,
            Analysis = analysis,
            Members = members,
            Group = new TopologyGroup(isInfra ? "infra" : "app", isInfra ? TopologyGroupKind.Infra : TopologyGroupKind.App,
                isTemplate ? instance.App!.Name : instance.Name, isTemplate ? "template" : instance.ProjectName, instance.Id == 0 ? null : instance.Id),
        };
    }

    private static IEnumerable<string> NetworksOf(ComposeServiceInfo service, ComposeAnalysis analysis, string project)
    {
        if (service.NetworkMode is not null)
        {
            var target = analysis.Services.FirstOrDefault(s => s.Name != service.Name && service.NetworkMode == "service:" + s.Name);
            return target is { NetworkMode: null } ? NetworksOf(target, analysis, project) : [];
        }
        var keys = service.HasExplicitNetworks ? service.Networks.Select(n => n.Key) : ["default"];
        return keys.Select(k => analysis.NetworkName(k) ?? $"{project}_{k}").Distinct();
    }

    private static TopologyNode ToNode(Stack stack, StackMember m, PanelSettings settings, bool used) =>
        new(m.Id, stack.Group.Id, TopologyNodeKind.Service, m.Service.Name)
        {
            Image = m.Image ?? (m.Service.HasBuild ? "built from source" : null),
            ContainerName = m.Service.ContainerName,
            NetworkMode = m.Service.NetworkMode,
            Ports = m.Service.Ports,
            Networks = m.Networks,
            Volumes = stack.Analysis.Volumes.Where(v => v.Service == m.Service.Name).Select(v => $"{v.Name} → {v.Target}").ToList(),
            OnSharedNetwork = m.Networks.Contains(settings.SharedNetwork),
            Used = used,
        };

    // ---- links ----------------------------------------------------------------------------------------------------

    private static void AddDeclaredLinks(Stack stack, LinkSet links)
    {
        foreach (var m in stack.Members)
        {
            foreach (var d in m.Service.DependsOn)
                if (stack.Find(d.Service) is { } target)
                    links.Add(m.Id, target.Id, TopologyEdgeKind.DependsOn, d.Condition is null ? "depends_on" : $"depends_on ({d.Condition})");
            foreach (var l in m.Service.Links)
                if (stack.Find(l.Service) is { } target) links.Add(m.Id, target.Id, TopologyEdgeKind.Connects, "links");
            if (m.Service.NetworkMode is { } mode && mode.StartsWith("service:", StringComparison.Ordinal) && stack.Find(mode["service:".Length..]) is { } peer)
                links.Add(m.Id, peer.Id, TopologyEdgeKind.DependsOn, "network_mode");
        }
    }

    /// <summary>Links from hostnames in the configuration. A name of the stack itself wins over the same name in <paramref name="shared"/>.</summary>
    private static void AddReferences(Stack stack, Stack? shared, LinkSet links)
    {
        foreach (var m in stack.Members)
            foreach (var (reason, hosts) in m.References)
                foreach (var host in hosts)
                {
                    var linked = m.Service.Links.FirstOrDefault(l => string.Equals(l.Alias, host, StringComparison.OrdinalIgnoreCase));
                    var own = linked is not null ? stack.Find(linked.Service) : stack.Members.FirstOrDefault(t => t.Names.Contains(host));
                    if (own is not null)
                    {
                        if (own != m) links.Add(m.Id, own.Id, TopologyEdgeKind.Connects, reason);
                        continue;
                    }
                    if (shared?.Members.FirstOrDefault(t => t.Names.Contains(host)) is not { } target) continue;
                    links.Add(m.Id, target.Id, TopologyEdgeKind.Connects, reason, warning: m.Networks.Intersect(target.Networks).Any()
                        ? null
                        : $"'{m.Service.Name}' shares no docker network with '{target.Service.Name}', so it cannot reach host '{host}'.");
                }
    }

    /// <summary>Internet → (cloudflared →) Caddy → proxy service. Returns the nodes that belong to no stack.</summary>
    private static List<TopologyNode> AddRoute(Stack main, Stack? shared, PanelSettings settings, bool isInfra, bool isTemplate, LinkSet links)
    {
        if (!settings.CaddyEnabled) return [];
        var instance = main.Instance;
        var target = isInfra ? null : main.Find(instance.EffectiveProxyService);
        var hasRoute = target is not null && instance.EffectiveProxyPort is not null && (isTemplate || !string.IsNullOrWhiteSpace(instance.PublicUrl));
        if (!isInfra && !hasRoute) return [];

        var caddy = shared?.Members.FirstOrDefault(m => m.Names.Contains(settings.CaddyContainer) && ImageName.Base(m.Image) == "caddy")
                    ?? shared?.Members.FirstOrDefault(m => ImageName.Base(m.Image) == "caddy")
                    ?? shared?.Members.FirstOrDefault(m => m.Names.Contains(settings.CaddyContainer));
        if (caddy is null && isInfra) return [];

        var pending = isInfra
            ? isTemplate || instance.DeployedConfigHash is null || instance.Status == InstanceStatus.Removed
            : isTemplate || ProxyRouteService.RouteFor(instance) is null;
        var extra = new List<TopologyNode> { new(InternetId, null, TopologyNodeKind.Internet, "Internet") };
        var proxyId = caddy?.Id ?? ExternalProxyId;
        if (caddy is null) extra.Add(new(ExternalProxyId, null, TopologyNodeKind.ExternalProxy, settings.CaddyContainer));

        var tunnel = settings.Ingress == IngressMode.CloudflareTunnel;
        var cloudflared = tunnel ? shared?.Members.FirstOrDefault(m => ImageName.Base(m.Image) == "cloudflared") : null;
        if (cloudflared is not null)
        {
            links.Add(InternetId, cloudflared.Id, TopologyEdgeKind.Route, "Cloudflare Tunnel", pending: pending);
            links.Add(cloudflared.Id, proxyId, TopologyEdgeKind.Route, "HTTP to the reverse proxy", pending: pending);
        }
        else
        {
            links.Add(InternetId, proxyId, TopologyEdgeKind.Route, tunnel ? "Cloudflare Tunnel" : "HTTP/HTTPS on ports 80 and 443", pending: pending);
        }
        if (target is not null)
        {
            var reason = isTemplate ? "public URL of each instance"
                : instance.IsAwaitingFirstDeploy || instance.Import?.PendingTakeover is not null ? $"{HostAndPath(instance)} (hand-written site until deployed by v-panel)"
                : HostAndPath(instance);
            links.Add(proxyId, target.Id, TopologyEdgeKind.Route, reason, label: $":{instance.EffectiveProxyPort}", pending: pending);
        }
        return extra;
    }

    private static string HostAndPath(AppInstance instance) =>
        UrlHelper.TryParse(instance.PublicUrl, out var u) ? u.Authority + UrlHelper.PathPrefix(u) : "public URL";

    /// <summary>
    /// Shared services the app relies on: linked from the app or carrying its web route, plus what those rely on in turn
    /// (e.g. a connection pooler and the database behind it).
    /// </summary>
    private static HashSet<string> UsedInfra(IReadOnlyList<TopologyEdge> edges, bool isInfra)
    {
        if (isInfra) return [];
        var used = edges.Where(e => e.Kind == TopologyEdgeKind.Route || e.From.StartsWith("app:", StringComparison.Ordinal))
            .SelectMany(e => new[] { e.From, e.To }).ToHashSet(StringComparer.Ordinal);
        while (edges.Any(e => used.Contains(e.From) && used.Add(e.To))) { }
        return used;
    }

    /// <summary>Collects links, merging everything known about the same pair of services into one.</summary>
    private sealed class LinkSet
    {
        private readonly List<TopologyEdge> _edges = [];

        public void Add(string from, string to, TopologyEdgeKind kind, string reason, string? label = null, bool pending = false, string? warning = null)
        {
            var i = _edges.FindIndex(e => e.From == from && e.To == to);
            if (i < 0)
            {
                _edges.Add(new TopologyEdge(from, to, kind, [reason], label, pending, warning));
                return;
            }
            var e = _edges[i];
            _edges[i] = e with
            {
                Kind = kind > e.Kind ? kind : e.Kind,
                Reasons = e.Reasons.Contains(reason) ? e.Reasons : [.. e.Reasons, reason],
                Label = e.Label ?? label,
                Pending = e.Pending || pending,
                Warning = e.Warning ?? warning,
            };
        }

        public IReadOnlyList<TopologyEdge> ToEdges() => _edges;
    }
}
