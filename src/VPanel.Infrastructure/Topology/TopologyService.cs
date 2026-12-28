using VPanel.Core.Abstractions;
using VPanel.Core.Domain;
using VPanel.Infrastructure.Deployments;
using VPanel.Infrastructure.Services;

namespace VPanel.Infrastructure.Topology;

/// <summary>Builds the service diagram of an app template or an instance, with live container states. Read-only.</summary>
public sealed class TopologyService(InstanceService instances, SettingsService settings, AppTypeRegistry registry, DockerHealth health)
{
    /// <summary>Diagram of a template, which may hold unsaved edits. Rendered like its first instance; only shared services have a state.</summary>
    public async Task<TopologyView> ForAppAsync(AppDefinition app, CancellationToken ct = default)
    {
        var s = settings.Get();
        var slug = string.IsNullOrWhiteSpace(app.Slug) ? "app" : app.Slug;
        var draft = new AppInstance
        {
            AppId = app.Id,
            App = app,
            Name = app.Name,
            Slug = app.IsSystem ? slug : slug + "-01",
            InstallPath = Path.Combine(s.AppsRoot, slug),
        };
        var infra = app.IsSystem ? null : await FindInfraAsync(ct);
        var graph = TopologyBuilder.Build(draft, infra, s, isTemplate: true);
        return new TopologyView(graph, await StatesAsync(graph, null, infra, ct));
    }

    public async Task<TopologyView> ForInstanceAsync(AppInstance instance, CancellationToken ct = default)
    {
        var infra = instance.App?.IsSystem == true ? null : await FindInfraAsync(ct);
        var graph = TopologyBuilder.Build(instance, infra, settings.Get());
        return new TopologyView(graph, await StatesAsync(graph, instance, infra, ct));
    }

    /// <summary>The shared infrastructure instance, preferring one that is deployed (an import can leave an unused template around).</summary>
    private async Task<AppInstance?> FindInfraAsync(CancellationToken ct) =>
        (await instances.ListAsync(ct: ct)).Select(i => i.Instance)
        .Where(i => i.App!.IsSystem && i.Status != InstanceStatus.Removed)
        .OrderBy(i => i.DeployedConfigHash is null ? 1 : 0).ThenBy(i => i.Id).FirstOrDefault();

    private async Task<IReadOnlyDictionary<string, TopologyState>> StatesAsync(TopologyGraph graph, AppInstance? instance, AppInstance? infra, CancellationToken ct)
    {
        var states = new Dictionary<string, TopologyState>(StringComparer.Ordinal);
        foreach (var target in new[] { instance, infra }.OfType<AppInstance>())
        {
            IReadOnlyList<ContainerInfo> containers = [];
            var failed = false;
            try { containers = await registry.Get(target.App!.Type).GetContainersAsync(target, settings.Get(), ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { failed = true; }
            failed |= containers.Count == 0 && health.Reachable == false;

            var groupId = target.App!.IsSystem ? "infra" : "app";
            foreach (var node in graph.Nodes.Where(n => n.GroupId == groupId))
                states[node.Id] = failed
                    ? new TopologyState(TopologyTone.Unknown, "unknown (Docker unreachable)", [])
                    : Summarize(containers.Where(c => c.Service == node.Name).ToList());
        }
        return states;
    }

    internal static TopologyState Summarize(IReadOnlyList<ContainerInfo> containers)
    {
        if (containers.Count == 0) return new(TopologyTone.Idle, "no container", []);
        var tones = containers.Select(Tone).ToList();
        // Scaled services: the worst container decides.
        var worst = tones.IndexOf(tones.Max());
        var text = containers.Count == 1 ? containers[0].Status
            : $"{containers.Count(c => c.State == "running")}/{containers.Count} running";
        return new(tones[worst], string.IsNullOrWhiteSpace(text) ? containers[worst].State : text, containers.Select(c => c.Name).ToList());

        static TopologyTone Tone(ContainerInfo c) => c.State switch
        {
            "running" when c.Status.Contains("(unhealthy)", StringComparison.Ordinal) => TopologyTone.Bad,
            "running" when c.Status.Contains("(health: starting)", StringComparison.Ordinal) => TopologyTone.Warn,
            "running" => TopologyTone.Ok,
            // One-shot jobs (database setup, migrations) end with 0; `stop` ends most servers with 143 (SIGTERM).
            "exited" when c.Status.StartsWith("Exited (0)", StringComparison.Ordinal) || c.Status.StartsWith("Exited (143)", StringComparison.Ordinal) => TopologyTone.Idle,
            // Killed: either by `stop` after its timeout or for running out of memory.
            "exited" when c.Status.StartsWith("Exited (137)", StringComparison.Ordinal) => TopologyTone.Warn,
            "created" => TopologyTone.Idle,
            "restarting" or "paused" => TopologyTone.Warn,
            _ => TopologyTone.Bad,
        };
    }
}
