using System.Runtime.CompilerServices;
using System.Text.Json;
using VPanel.Core.Configuration;
using VPanel.Core.Domain;
using VPanel.Infrastructure.Seed;
using VPanel.Infrastructure.Topology;
using VPanel.Tests.Engine;

namespace VPanel.Tests.Topology;

public class TopologyBuilderTests
{
    private static readonly PanelSettings Tunnel = TestData.Settings() with { Ingress = IngressMode.CloudflareTunnel };

    private static AppInstance Infra() => new()
    {
        Id = 9,
        Name = "shared-infra",
        Slug = "shared-infra",
        InstallPath = "/opt/vpanel/apps/shared-infra",
        DeployedConfigHash = "x",
        Status = InstanceStatus.Running,
        App = new AppDefinition { Name = "Shared infrastructure", IsSystem = true, ComposeTemplate = BuiltInTemplates.InfraCompose, EnvTemplate = BuiltInTemplates.InfraEnv("infra-secret") },
    };

    private static AppInstance App(string compose, string env = "", string? publicUrl = "https://shop.example.com/a", bool deployed = true)
    {
        var i = TestData.Instance(publicUrl: publicUrl);
        i.App!.ComposeTemplate = compose;
        i.App.EnvTemplate = env;
        i.EnvOverrides = "";
        i.DeployedConfigHash = deployed ? "x" : null;
        i.Status = deployed ? InstanceStatus.Running : InstanceStatus.Draft;
        return i;
    }

    private static TopologyEdge? Edge(TopologyGraph g, string from, string to) => g.Edges.SingleOrDefault(e => e.From == from && e.To == to);

    private static string Sample(string file, [CallerFilePath] string here = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(here)!, "../../../samples/apps/postgres-app", file));

    [Fact]
    public void Sample_app_links_to_the_shared_postgres_without_leaking_values()
    {
        var app = App(Sample("docker-compose.yml"), Sample(".env"));
        var g = TopologyBuilder.Build(app, Infra(), Tunnel);

        Assert.Empty(g.Issues);
        Assert.Equal([TopologyGroupKind.Infra, TopologyGroupKind.App], g.Groups.Select(x => x.Kind));
        Assert.Equal(["infra:cloudflared", "infra:caddy", "infra:postgres"], g.Nodes.Where(n => n.GroupId == "infra").Select(n => n.Id));
        Assert.All(g.Nodes, n => Assert.True(n.Used));

        var toDb = Edge(g, "app:web", "infra:postgres")!;
        Assert.Equal((TopologyEdgeKind.Connects, null), (toDb.Kind, toDb.Warning));
        Assert.Equal(["PGWEB_DATABASE_URL"], toDb.Reasons);
        Assert.Equal(["PGHOST"], Edge(g, "app:db-init", "infra:postgres")!.Reasons);
        Assert.Equal(["depends_on (service_completed_successfully)"], Edge(g, "app:web", "app:db-init")!.Reasons);

        var json = JsonSerializer.Serialize(g);
        Assert.DoesNotContain("change-me", json);
        Assert.DoesNotContain("infra-secret", json);
    }

    [Fact]
    public void Route_goes_through_the_tunnel_or_straight_to_caddy()
    {
        var app = App("services:\n  web:\n    image: nginx\n");
        var g = TopologyBuilder.Build(app, Infra(), Tunnel);
        Assert.NotNull(Edge(g, "internet", "infra:cloudflared"));
        Assert.Equal(TopologyEdgeKind.Route, Edge(g, "infra:cloudflared", "infra:caddy")!.Kind);
        var last = Edge(g, "infra:caddy", "app:web")!;
        Assert.Equal((":80", false), (last.Label, last.Pending));
        Assert.Equal(["shop.example.com/a"], last.Reasons);
        Assert.False(g.Node("infra:postgres")!.Used);
        Assert.True(g.Node("app:web")!.OnSharedNetwork); // through the generated override

        g = TopologyBuilder.Build(app, Infra(), TestData.Settings());
        Assert.NotNull(Edge(g, "internet", "infra:caddy"));
        Assert.Null(Edge(g, "internet", "infra:cloudflared"));
        Assert.False(g.Node("infra:cloudflared")!.Used);
    }

    [Fact]
    public void Route_is_pending_until_live_and_absent_without_url()
    {
        const string compose = "services:\n  web:\n    image: nginx\n";
        Assert.True(Edge(TopologyBuilder.Build(App(compose, deployed: false), Infra(), Tunnel), "infra:caddy", "app:web")!.Pending);
        Assert.True(Edge(TopologyBuilder.Build(App(compose, publicUrl: null), Infra(), Tunnel, isTemplate: true), "infra:caddy", "app:web")!.Pending);

        var imported = App(compose);
        imported.DeployedConfigHash = AppInstance.ImportedHash;
        var edge = Edge(TopologyBuilder.Build(imported, Infra(), Tunnel), "infra:caddy", "app:web")!;
        Assert.True(edge.Pending);
        Assert.Contains("hand-written", edge.Reasons[0]);

        var noUrl = TopologyBuilder.Build(App(compose, publicUrl: null), Infra(), Tunnel);
        Assert.Null(noUrl.Node("internet"));
        Assert.DoesNotContain(noUrl.Edges, e => e.Kind == TopologyEdgeKind.Route);
        Assert.Null(TopologyBuilder.Build(App(compose), Infra(), Tunnel with { CaddyEnabled = false }).Node("internet"));
    }

    [Fact]
    public void Own_service_wins_over_a_shared_one_with_the_same_name()
    {
        var g = TopologyBuilder.Build(App("""
            services:
              web:
                image: app
                environment: [DB_HOST=postgres]
                networks: [default, shared]
              postgres:
                image: postgres:18
            networks:
              shared: { external: true, name: "${VPANEL_SHARED_NETWORK}" }
            """), Infra(), Tunnel);
        Assert.NotNull(Edge(g, "app:web", "app:postgres"));
        Assert.Null(Edge(g, "app:web", "infra:postgres"));
    }

    [Fact]
    public void Shared_network_alone_is_no_link_and_a_missing_network_is_a_warning()
    {
        var g = TopologyBuilder.Build(App("""
            services:
              web:
                image: app
              idle:
                image: app
                networks: [shared]
              worker:
                image: app
                env_file: .env
            networks:
              shared: { external: true, name: "${VPANEL_SHARED_NETWORK}" }
            """, "DB_HOST=postgres\n"), Infra(), Tunnel);
        Assert.True(g.Node("app:idle")!.OnSharedNetwork);
        Assert.DoesNotContain(g.Edges, e => e.From == "app:idle");
        Assert.Null(Edge(g, "app:web", "infra:postgres")); // .env is only interpolation unless env_file loads it
        Assert.Contains("shares no docker network", Edge(g, "app:worker", "infra:postgres")!.Warning);
    }

    [Fact]
    public void Merge_keys_links_aliases_and_network_mode()
    {
        var g = TopologyBuilder.Build(App("""
            x-env: &env
              REDIS_URL: redis://cache:6379
            x-base: &base
              image: app
              environment: { <<: *env, MODE: a }
            services:
              web:
                <<: *base
                links: ["db:database"]
                environment: { <<: *env, DB_HOST: database }
              job:
                <<: *base
              side:
                image: vpn
                network_mode: service:web
              db: { image: mysql }
              redis:
                image: redis
                networks: { default: { aliases: [cache] } }
            """), null, Tunnel);
        Assert.NotNull(Edge(g, "app:web", "app:redis"));
        Assert.NotNull(Edge(g, "app:job", "app:redis"));
        Assert.Equal(["links", "DB_HOST"], Edge(g, "app:web", "app:db")!.Reasons);
        Assert.Equal(["network_mode"], Edge(g, "app:side", "app:web")!.Reasons);
    }

    [Fact]
    public void Without_managed_infra_the_proxy_is_a_single_external_node()
    {
        var g = TopologyBuilder.Build(App("services:\n  web:\n    image: nginx\n"), null, Tunnel);
        Assert.Equal(TopologyNodeKind.ExternalProxy, g.Node("proxy")!.Kind);
        Assert.NotNull(Edge(g, "internet", "proxy"));
        Assert.NotNull(Edge(g, "proxy", "app:web"));
        Assert.Equal(["app"], g.Groups.Select(x => x.Id));
    }

    [Fact]
    public void Shared_infrastructure_itself_has_one_boundary()
    {
        var g = TopologyBuilder.Build(Infra(), null, Tunnel);
        Assert.Equal(TopologyGroupKind.Infra, Assert.Single(g.Groups).Kind);
        Assert.False(Edge(g, "internet", "infra:cloudflared")!.Pending);
        Assert.All(g.Nodes, n => Assert.True(n.Used));
    }

    [Theory]
    [InlineData("")]
    [InlineData("services:\n  web: [\n")]
    [InlineData("services: {}\n")]
    public void Broken_compose_reports_issues_and_still_draws_the_infrastructure(string compose)
    {
        var g = TopologyBuilder.Build(App(compose), Infra(), Tunnel);
        Assert.NotEmpty(g.Issues);
        Assert.Equal(["infra"], g.Groups.Select(x => x.Id));
    }

    [Fact]
    public void Layout_handles_cycles_and_never_overlaps()
    {
        var services = string.Concat(Enumerable.Range(0, 20).Select(i => $"  s{i}:\n    image: x\n    depends_on: [s{(i < 8 ? (i + 1) % 8 : 0)}]\n"));
        var g = TopologyBuilder.Build(App("services:\n  web:\n    image: x\n" + services), Infra(), Tunnel);
        Assert.Equal(21, g.Nodes.Count(n => n.GroupId == "app"));

        var n = g.Nodes;
        for (var i = 0; i < n.Count; i++)
            for (var j = i + 1; j < n.Count; j++)
                Assert.True(Math.Abs(n[i].X - n[j].X) >= TopologyLayout.NodeWidth || Math.Abs(n[i].Y - n[j].Y) >= TopologyLayout.NodeHeight, $"{n[i].Id} / {n[j].Id}");

        var infraRight = n.Where(x => x.GroupId == "infra").Max(x => x.X) + TopologyLayout.NodeWidth + TopologyLayout.GroupPadding;
        Assert.True(infraRight < n.Where(x => x.GroupId == "app").Min(x => x.X) - TopologyLayout.GroupPadding);
        Assert.True(n.Single(x => x.Id == "internet").X + TopologyLayout.NodeWidth < n.Where(x => x.GroupId == "infra").Min(x => x.X) - TopologyLayout.GroupPadding);
    }
}
