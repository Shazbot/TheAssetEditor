using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using WH3AssetHost;
using FakeRuntimeFactory = Test.ImportExport.Exporting.AssetHostPipeServerTests.FakeRuntimeFactory;

namespace Test.ImportExport.Exporting;

public sealed class AssetHostSocketServerTests
{
    private const string Token = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Test]
    public async Task SocketServer_SendsTokenFirstThenServesFrames()
    {
        var factory = new FakeRuntimeFactory();
        await using var session = await Session.StartAsync(factory);

        var stream = session.Client.GetStream();
        await SendAsync(stream, "hello-1", "hello");
        using var hello = await ReadJsonAsync(stream);
        Assert.That(hello.RootElement.GetProperty("success").GetBoolean(), Is.True);

        await SendAsync(stream, "shutdown-1", "shutdown");
        using var shutdown = await ReadJsonAsync(stream);
        Assert.That(shutdown.RootElement.GetProperty("success").GetBoolean(), Is.True);
        await session.Server;
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task SocketServer_EndsWhenTheConnectionCloses(bool reset)
    {
        var factory = new FakeRuntimeFactory();
        await using var session = await Session.StartAsync(factory);

        var stream = session.Client.GetStream();
        await NamedPipeFrameProtocol.WriteJsonFrameAsync(stream, JsonSerializer.SerializeToElement(new
        {
            protocolVersion = AssetHostProtocol.ProtocolVersion,
            requestId = "init",
            command = "initialize",
            packPaths = new[] { "base.pack" },
            outputRoot = Path.Combine(Path.GetTempPath(), "asset-host-socket", Guid.NewGuid().ToString("N"))
        }));
        using var initialize = await ReadJsonAsync(stream);
        Assert.That(initialize.RootElement.GetProperty("success").GetBoolean(), Is.True);

        // A zero linger time turns the close into a reset.
        if (reset)
            session.Client.LingerState = new LingerOption(true, 0);
        session.Client.Close();

        await session.Server;
        Assert.That(factory.Created.Single().Disposed, Is.True);
    }

    [Test]
    public async Task SocketServer_FailsWhenNothingListens()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var server = new AssetHostPipeServer(new FakeRuntimeFactory());
        Assert.That(
            async () => await server.RunConnectAsync(new AssetHostConnectInfo(port, Token)),
            Throws.InstanceOf<SocketException>().Or.InstanceOf<TimeoutException>());
    }

    [Test]
    public void ConnectInfo_LoadsAValidFileAndHidesTheToken()
    {
        using var file = new TemporaryFile($"{{\"port\":1234,\"token\":\"{Token}\"}}");

        Assert.That(AssetHostConnectInfo.TryLoad(file.Path, out var info, out var error), Is.True);
        Assert.That(error, Is.Null);
        Assert.That(info, Is.EqualTo(new AssetHostConnectInfo(1234, Token)));
        Assert.That(info!.ToString(), Does.Not.Contain(Token));
    }

    [TestCase("")]
    [TestCase("[]")]
    [TestCase("{\"port\":1234}")]
    [TestCase("{\"token\":\"TOKEN\"}")]
    [TestCase("{\"port\":0,\"token\":\"TOKEN\"}")]
    [TestCase("{\"port\":65536,\"token\":\"TOKEN\"}")]
    [TestCase("{\"port\":\"1234\",\"token\":\"TOKEN\"}")]
    [TestCase("{\"port\":1234,\"token\":\"abc\"}")]
    [TestCase("{\"port\":1234,\"token\":\"TOKEN0\"}")]
    [TestCase("{\"port\":1234,\"token\":\"TOKEN\",\"host\":\"example.invalid\"}")]
    [TestCase("{\"port\":1234,\"port\":1235,\"token\":\"TOKEN\"}")]
    public void ConnectInfo_RejectsBadFiles(string content)
    {
        using var file = new TemporaryFile(content.Replace("TOKEN", Token));

        Assert.That(AssetHostConnectInfo.TryLoad(file.Path, out var info, out var error), Is.False);
        Assert.That(info, Is.Null);
        Assert.That(error, Is.Not.Empty.And.Not.Contains(Token));
    }

    [Test]
    public void ConnectInfo_RejectsMissingAndOversizedFiles()
    {
        using var file = new TemporaryFile(new string(' ', 5000));

        Assert.That(AssetHostConnectInfo.TryLoad(file.Path, out _, out var tooLarge), Is.False);
        Assert.That(tooLarge, Does.Contain("too large"));
        Assert.That(AssetHostConnectInfo.TryLoad(file.Path + ".missing", out _, out var missing), Is.False);
        Assert.That(missing, Does.Contain("could not be read"));
    }

    [Test]
    public void ServeParse_ConnectNeedsNoParentAndExcludesPipe()
    {
        var request = ServeCliRequest.Parse(["serve", "--connect", "connect.json"]);
        var withParent = ServeCliRequest.Parse(["serve", "--connect", "connect.json", "--parent-pid", "12"]);
        var both = ServeCliRequest.Parse(["serve", "--connect", "connect.json", "--pipe", "wh3-host"]);
        var missing = ServeCliRequest.Parse(["serve", "--connect"]);

        Assert.That(request.Error, Is.Null);
        Assert.That(request.ConnectFile, Is.EqualTo("connect.json"));
        Assert.That(request.ParentProcessId, Is.Null);
        Assert.That(withParent.ParentProcessId, Is.EqualTo(12));
        Assert.That(both.Error, Does.Contain("mutually exclusive"));
        Assert.That(missing.Error, Does.Contain("--connect requires"));
    }

    private static Task SendAsync(Stream stream, string requestId, string command)
        => NamedPipeFrameProtocol.WriteJsonFrameAsync(
            stream,
            JsonSerializer.SerializeToElement(new
            {
                protocolVersion = AssetHostProtocol.ProtocolVersion,
                requestId,
                command
            }));

    private static async Task<JsonDocument> ReadJsonAsync(Stream stream)
    {
        var payload = await NamedPipeFrameProtocol.ReadFrameAsync(stream);
        Assert.That(payload, Is.Not.Null);
        return JsonDocument.Parse(payload!);
    }

    private sealed class Session : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cancellation;

        private Session(TcpListener listener, CancellationTokenSource cancellation, TcpClient client, Task server)
        {
            _listener = listener;
            _cancellation = cancellation;
            Client = client;
            Server = server;
        }

        public TcpClient Client { get; }
        public Task Server { get; }

        public static async Task<Session> StartAsync(IAssetHostRuntimeFactory factory)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var server = new AssetHostPipeServer(factory).RunConnectAsync(
                new AssetHostConnectInfo(((IPEndPoint)listener.LocalEndpoint).Port, Token),
                cancellationToken: cancellation.Token);
            var client = await listener.AcceptTcpClientAsync(cancellation.Token);
            var token = new byte[Token.Length];
            await client.GetStream().ReadExactlyAsync(token, cancellation.Token);
            Assert.That(Encoding.ASCII.GetString(token), Is.EqualTo(Token));
            return new Session(listener, cancellation, client, server);
        }

        public async ValueTask DisposeAsync()
        {
            _cancellation.Cancel();
            try
            {
                await Server;
            }
            catch (OperationCanceledException)
            {
            }
            Client.Dispose();
            _listener.Stop();
            _cancellation.Dispose();
        }
    }

    private sealed class TemporaryFile : IDisposable
    {
        public TemporaryFile(string content)
        {
            Path = System.IO.Path.GetTempFileName();
            File.WriteAllText(Path, content);
        }

        public string Path { get; }

        public void Dispose() => File.Delete(Path);
    }
}
