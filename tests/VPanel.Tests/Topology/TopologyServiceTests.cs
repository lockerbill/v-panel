using VPanel.Core.Abstractions;
using VPanel.Core.Domain;
using VPanel.Infrastructure.Deployments;
using VPanel.Infrastructure.Services;
using VPanel.Infrastructure.Topology;
using VPanel.Tests.Services;

namespace VPanel.Tests.Topology;

public class TopologyServiceTests
{
    private static string Ps(string service, string state, string status) =>
        $$"""{"Names":"{{service}}-1","State":"{{state}}","Status":"{{status}}","Image":"x","Ports":"","Labels":"com.docker.compose.service={{service}}"}""";

    private static async Task<AppInstance> WhoamiAsync(ServiceTestHost host)
    {
        var app = (await host.Get<AppService>().ListAsync()).Single(a => a.App.Slug == "whoami").App;
        var draft = await host.Get<InstanceService>().NewDraftAsync(app.Id);
        draft.PublicUrl = "https://who.example.com";
        var saved = await host.Get<InstanceService>().SaveAsync(draft, "test");
        return (await host.Get<InstanceService>().GetAsync(saved.Value!.Id))!;
    }

    [Fact]
    public async Task Instance_view_has_states_of_the_app_and_the_shared_services()
    {
        await using var host = await ServiceTestHost.CreateAsync();
        host.Runner
            .Before(a => a.Contains("label=com.docker.compose.project=vp-whoami-01"), new ProcessResult(0, Ps("web", "running", "Up 2 minutes (unhealthy)"), ""))
            .Before(a => a.Contains("label=com.docker.compose.project=vp-shared-infra"), new ProcessResult(0, Ps("caddy", "running", "Up 1 hour"), ""));
        var view = await host.Get<TopologyService>().ForInstanceAsync(await WhoamiAsync(host));

        Assert.Equal(TopologyTone.Bad, view.States["app:web"].Tone);
        Assert.Equal(TopologyTone.Ok, view.States["infra:caddy"].Tone);
        Assert.Equal("no container", view.States["infra:postgres"].Text);
        Assert.NotNull(view.Graph.Groups.Single(g => g.Kind == TopologyGroupKind.Infra).InstanceId);
    }

    [Fact]
    public async Task Diagram_is_drawn_when_docker_is_down()
    {
        await using var host = await ServiceTestHost.CreateAsync();
        host.Runner.Before(a => a.FirstOrDefault() == "ps", new ProcessResult(1, "", "Cannot connect to the Docker daemon"));
        host.Get<DockerHealth>().Report(false, "down");
        var view = await host.Get<TopologyService>().ForInstanceAsync(await WhoamiAsync(host));
        Assert.NotNull(view.Graph.Node("app:web"));
        Assert.All(view.States.Values, s => Assert.Equal(TopologyTone.Unknown, s.Tone));
    }

    [Fact]
    public async Task Unsaved_template_can_be_drawn()
    {
        await using var host = await ServiceTestHost.CreateAsync();
        var app = new AppDefinition { ComposeTemplate = "services:\n  web:\n    image: nginx\n", DefaultProxyService = "web", DefaultProxyPort = 80 };
        var view = await host.Get<TopologyService>().ForAppAsync(app);
        Assert.True(view.Graph.Edges.Single(e => e.To == "app:web").Pending);
        Assert.DoesNotContain("app:web", view.States.Keys);
    }

    [Theory]
    [InlineData("exited", "Exited (0) 1 hour ago", TopologyTone.Idle)]
    [InlineData("exited", "Exited (1) 1 hour ago", TopologyTone.Bad)]
    [InlineData("running", "Up 1 second (health: starting)", TopologyTone.Warn)]
    public void State_tones(string state, string status, TopologyTone expected) =>
        Assert.Equal(expected, TopologyService.Summarize([new ContainerInfo("c", "web", state, status, "", "")]).Tone);

    [Fact]
    public void Scaled_service_takes_the_state_of_its_worst_container()
    {
        var s = TopologyService.Summarize([new("a", "web", "running", "Up", "", ""), new("b", "web", "exited", "Exited (1)", "", "")]);
        Assert.Equal((TopologyTone.Bad, "1/2 running"), (s.Tone, s.Text));
    }
}
