using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Data.Models;
using Moq;
using SharedLibraryCore;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Database.Models;
using SharedLibraryCore.Interfaces;
using Xunit;
using Plugin = SharedBanListPlugin.SharedBanListPlugin;

namespace SharedBanListPlugin.Tests;

public class PluginTests
{
    private readonly Mock<IManager> _manager = new();
    private readonly Mock<Server> _server;
    private readonly ConcurrentQueue<GameEvent> _events = new();
    private readonly ApiStub _api = new();

    public PluginTests()
    {
        _manager.Setup(m => m.GetApplicationSettings().Configuration()).Returns(new ApplicationConfiguration());
        _manager.Setup(m => m.AddEvent(It.IsAny<GameEvent>())).Callback<GameEvent>(_events.Enqueue);
        var services = new Mock<IServiceProvider>();
        services.Setup(s => s.GetService(typeof(DefaultSettings))).Returns(new DefaultSettings());
#pragma warning disable CS0612 // IW4MAdmin's Server constructor still requires the legacy logger.
        _server = new Mock<Server>(Mock.Of<Microsoft.Extensions.Logging.ILogger<Server>>(), Mock.Of<ILogger>(),
            new ServerConfiguration(), _manager.Object, Mock.Of<IRConConnectionFactory>(),
            Mock.Of<IGameLogReaderFactory>(), services.Object);
#pragma warning restore CS0612
        _manager.Setup(m => m.GetServers()).Returns(new[] { _server.Object });
    }

    private Plugin CreatePlugin(string method = "kick") => new(new Plugin.PluginConfig
    {
        ApiEndpoint = "https://example.invalid/api.php", ApiKey = "test", BanMethod = method
    }, new HttpClient(_api));

    private EFClient Connect(long id, int slot = 2)
    {
        var client = new EFClient
        {
            ClientNumber = slot, NetworkId = id, ClientId = slot + 10, CurrentServer = _server.Object,
            CurrentAlias = new EFAlias { Name = "Player", IPAddress = BitConverter.ToInt32(new byte[] { 192, 0, 2, 1 }) },
            State = EFClient.ClientState.Connected
        };
        _server.Object.Clients[slot] = client;
        return client;
    }

    [Fact]
    public async Task SyncKicksOnlyTheOnlineMatchOnce()
    {
        var match = Connect(42);
        var other = Connect(55, 3);
        _api.Json = """[null,{"player_id":"42","reason":"test"},{"player_id":42},{"player_id":"77","ip_address":"192.0.2.1"}]""";
        var plugin = CreatePlugin();
        await plugin.SyncBansAsync(_manager.Object);

        var kick = Assert.Single(_events);
        Assert.Equal(GameEvent.EventType.Kick, kick.Type);
        Assert.Same(match, kick.Target);
        Assert.Equal("SharedBanList: test", kick.Data);
        Assert.Equal(EFClient.ClientState.Connected, other.State);
        _server.Verify(s => s.ExecuteCommandAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal("Bearer test", Assert.Single(_api.Requests).Authorization);
    }

    [Fact]
    public async Task ConnectUsesOriginAndRejectsReusedSlots()
    {
        var plugin = CreatePlugin();
        var departed = Connect(42);
        var replacement = Connect(99);
        await plugin.OnEventAsync(new GameEvent { Type = GameEvent.EventType.Connect, Origin = departed }, _server.Object);
        Assert.Empty(_events);
        Assert.Equal(EFClient.ClientState.Connected, replacement.State);

        var match = Connect(42, 4);
        await plugin.OnEventAsync(new GameEvent { Type = GameEvent.EventType.Connect, Origin = match }, _server.Object);
        Assert.Same(match, Assert.Single(_events).Target);
    }

    [Fact]
    public async Task ConcurrentConnectsShareOnlyThePendingRequest()
    {
        var plugin = CreatePlugin();
        var first = Connect(42);
        var second = Connect(55, 3);
        _api.Json = """[{"player_id":"42"},{"player_id":"55"}]""";
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _api.WaitForResponse = gate.Task;
        var a = plugin.OnEventAsync(new GameEvent { Type = GameEvent.EventType.Connect, Origin = first }, _server.Object);
        var b = plugin.OnEventAsync(new GameEvent { Type = GameEvent.EventType.Connect, Origin = second }, _server.Object);
        gate.SetResult();
        await Task.WhenAll(a, b);
        Assert.Single(_api.Requests);
        Assert.Equal(2, _events.Count);

        _api.Json = "[]";
        var reconnected = Connect(42);
        await plugin.OnEventAsync(new GameEvent { Type = GameEvent.EventType.Connect, Origin = reconnected }, _server.Object);
        Assert.Equal(2, _api.Requests.Count);
        Assert.Equal(EFClient.ClientState.Connected, reconnected.State);
    }

    [Fact]
    public async Task FailedApiRequestsNeverTriggerActionsAndCanBeRetried()
    {
        var plugin = CreatePlugin();
        var match = Connect(42);
        _api.Status = HttpStatusCode.Unauthorized;
        await plugin.SyncBansAsync(_manager.Object);
        Assert.Empty(_events);
        _api.Status = HttpStatusCode.OK;
        await plugin.SyncBansAsync(_manager.Object);
        Assert.Same(match, Assert.Single(_events).Target);
    }

    [Fact]
    public async Task BanClientUsesSlotAndNeverCommandsForAbsentPlayersOrBots()
    {
        var plugin = CreatePlugin("banclient");
        await plugin.SyncBansAsync(_manager.Object);
        var bot = Connect(42);
        bot.IPAddress = -1;
        await plugin.SyncBansAsync(_manager.Object);
        _server.Verify(s => s.ExecuteCommandAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        Connect(42);
        _api.Json = """[{"player_id":"42","reason":"bad;\n\"text"}]""";
        await plugin.SyncBansAsync(_manager.Object);
        _server.Verify(s => s.ExecuteCommandAsync("banclient 2 SharedBanList: badtext", default), Times.Once);
    }

    [Fact]
    public async Task IpModeUsesOnlyMatchingLiveAddresses()
    {
        var plugin = CreatePlugin("ipban");
        var match = Connect(55);
        _api.Json = """[{"player_id":"42","ip_address":"192.0.2.1","reason":"shared"}]""";
        await plugin.SyncBansAsync(_manager.Object);
        _server.Verify(s => s.ExecuteCommandAsync("ban 192.0.2.1 SharedBanList: shared", default), Times.Once);

        _api.Json = """[{"player_id":"55","ip_address":"192.0.2.2"}]""";
        await plugin.SyncBansAsync(_manager.Object);
        _server.Verify(s => s.ExecuteCommandAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Same(match, Assert.Single(_events).Target);
    }

    [Fact]
    public async Task BanAndUnbanKeepThePhpWriteContract()
    {
        var plugin = CreatePlugin();
        var match = Connect(42);
        await plugin.OnEventAsync(new GameEvent { Type = GameEvent.EventType.Ban, Target = match, Data = "test" }, _server.Object);
        await plugin.OnEventAsync(new GameEvent { Type = GameEvent.EventType.Unban, Target = match }, _server.Object);
        Assert.Equal(2, _api.Requests.Count);
        Assert.Equal(HttpMethod.Post, _api.Requests[0].Method);
        using var post = JsonDocument.Parse(_api.Requests[0].Body!);
        Assert.Equal("42", post.RootElement.GetProperty("PlayerId").GetString());
        Assert.Equal("test", post.RootElement.GetProperty("Reason").GetString());
        Assert.Equal(HttpMethod.Delete, _api.Requests[1].Method);
        Assert.Equal("?player_id=42", _api.Requests[1].Query);
        Assert.All(_api.Requests, r => Assert.Equal("Bearer test", r.Authorization));
    }

    private sealed class ApiStub : HttpMessageHandler
    {
        public string Json { get; set; } = """[{"player_id":"42"}]""";
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public Task WaitForResponse { get; set; } = Task.CompletedTask;
        public List<(HttpMethod Method, string? Authorization, string? Query, string? Body)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests.Add((request.Method, request.Headers.Authorization?.ToString(), request.RequestUri?.Query,
                request.Content == null ? null : await request.Content.ReadAsStringAsync(token)));
            await WaitForResponse;
            return new HttpResponseMessage(Status) { Content = new StringContent(Json) };
        }
    }
}
