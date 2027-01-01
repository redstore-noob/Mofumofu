using System.Net;
using System.Net.Http;
using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

public sealed class AnnouncementServiceTests
{
    private const string ConfirmOnly = """{"id":"notice-1","title":"公告","body":"第一行\n第二行"}""";
    private const string WithLink = """{"id":"notice-2","title":"公告","body":"正文","url":"https://example.com/news","buttonText":"看详情"}""";

    [Fact]
    public async Task Primary_can_publish_a_confirm_only_announcement()
    {
        using var handler = new StubHandler(_ => Response(ConfirmOnly));
        using var client = new HttpClient(handler);

        var announcement = await AnnouncementService.FetchAsync(client);

        Assert.NotNull(announcement);
        Assert.Equal("notice-1", announcement.Id);
        Assert.Equal("公告", announcement.Title);
        Assert.Equal("第一行\n第二行", announcement.Body);
        Assert.Null(announcement.Url);
        Assert.Equal(["project-mofumofu.online"], handler.Hosts);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "")]
    [InlineData(HttpStatusCode.OK, "<html>fallback page</html>")]
    [InlineData(HttpStatusCode.OK, """{"id":"invalid","title":"公告","body":"正文","url":"file:///test"}""")]
    public async Task Unusable_primary_falls_back_to_GitHub_Pages(HttpStatusCode status, string body)
    {
        using var handler = new StubHandler(host => host == "project-mofumofu.online"
            ? Response(body, status)
            : Response(WithLink));
        using var client = new HttpClient(handler);

        var announcement = await AnnouncementService.FetchAsync(client);

        Assert.NotNull(announcement);
        Assert.Equal("https://example.com/news", announcement.Url?.AbsoluteUri);
        Assert.Equal("看详情", announcement.ButtonText);
        Assert.Equal(["project-mofumofu.online", "redstore-noob.github.io"], handler.Hosts);
    }

    [Fact]
    public async Task Explicitly_empty_primary_does_not_revive_an_old_mirror_announcement()
    {
        using var handler = new StubHandler(_ => Response("null"));
        using var client = new HttpClient(handler);

        Assert.Null(await AnnouncementService.FetchAsync(client));
        Assert.Single(handler.Hosts);
    }

    [Fact]
    public void Shown_ids_survive_settings_round_trip_and_default_to_empty()
    {
        var settings = new LocalSettings { ShownAnnouncementIds = ["notice-1", "notice-2"] };

        Assert.Equal(settings.ShownAnnouncementIds,
            LocalSettings.DeserializeFromYaml(LocalSettings.SerializeToYaml(settings)).ShownAnnouncementIds);
        Assert.Empty(LocalSettings.DeserializeFromYaml("Theme: light").ShownAnnouncementIds);
    }

    private static HttpResponseMessage Response(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body) };

    private sealed class StubHandler(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Hosts { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("/announcement.json", request.RequestUri!.AbsolutePath);
            string host = request.RequestUri.Host;
            Hosts.Add(host);
            return Task.FromResult(respond(host));
        }
    }
}
