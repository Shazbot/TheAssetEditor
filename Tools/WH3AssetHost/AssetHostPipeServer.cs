using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Serilog;

namespace WH3AssetHost;

/// <summary>
/// Serves one client over one byte stream: a named pipe this host creates, or a
/// loopback TCP connection this host opens. A single dispatch loop is
/// intentional: pack replacement, export, and shutdown cannot overlap.
/// </summary>
public sealed class AssetHostPipeServer
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(30);
    private readonly IAssetHostRuntimeFactory _runtimeFactory;
    private readonly ILogger _logger;

    public AssetHostPipeServer(IAssetHostRuntimeFactory runtimeFactory)
    {
        _runtimeFactory = runtimeFactory ?? throw new ArgumentNullException(nameof(runtimeFactory));
        _logger = Log.ForContext<AssetHostPipeServer>();
    }

    public async Task RunAsync(
        string pipeName,
        int? parentProcessId = null,
        CancellationToken cancellationToken = default)
    {
        ValidatePipeName(pipeName);
        await RunWithParentMonitorAsync(parentProcessId, async stop =>
        {
            var pipeStartupStopwatch = Stopwatch.StartNew();
            using var pipe = new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                maxNumberOfServerInstances: 1,
                transmissionMode: PipeTransmissionMode.Byte,
                options: PipeOptions.Asynchronous);
            pipeStartupStopwatch.Stop();
            _logger.Information(
                "Asset host pipe created in {PipeStartupMs}ms; waiting for client",
                pipeStartupStopwatch.ElapsedMilliseconds);

            var connectionWaitStopwatch = Stopwatch.StartNew();
            await pipe.WaitForConnectionAsync(stop);
            connectionWaitStopwatch.Stop();
            _logger.Information(
                "Asset host pipe client connected after {ConnectionWaitMs}ms",
                connectionWaitStopwatch.ElapsedMilliseconds);
            await ServeStreamAsync(pipe, stop);
        }, cancellationToken);
    }

    /// <summary>
    /// Connects to a listener on 127.0.0.1, proves who we are with the one-time
    /// token and then serves the same frame protocol as the pipe mode. Used where
    /// a named pipe cannot reach the manager (the host runs under Proton).
    /// </summary>
    public async Task RunConnectAsync(
        AssetHostConnectInfo connectInfo,
        int? parentProcessId = null,
        CancellationToken cancellationToken = default,
        TimeSpan? connectTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(connectInfo);
        await RunWithParentMonitorAsync(parentProcessId, async stop =>
        {
            using var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                deadline.CancelAfter(connectTimeout ?? DefaultConnectTimeout);
                try
                {
                    await client.ConnectAsync(IPAddress.Loopback, connectInfo.Port, deadline.Token);
                }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                {
                    throw new TimeoutException("Timed out connecting to the asset host manager on 127.0.0.1.");
                }
            }

            var stream = client.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes(connectInfo.Token), stop);
            _logger.Information("Asset host connected to the manager on 127.0.0.1");
            await ServeStreamAsync(stream, stop);
        }, cancellationToken);
    }

    private async Task ServeStreamAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var dispatcher = new AssetHostDispatcher(
            _runtimeFactory,
            new HostMissingSkeletonDecision(stream, cancellationToken));
        await ServeClientAsync(stream, dispatcher, cancellationToken);
    }

    private static async Task RunWithParentMonitorAsync(
        int? parentProcessId,
        Func<CancellationToken, Task> serve,
        CancellationToken cancellationToken)
    {
        if (parentProcessId is <= 0)
            throw new ArgumentOutOfRangeException(nameof(parentProcessId), "The parent PID must be positive.");

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var parentMonitor = parentProcessId.HasValue
            ? MonitorParentAsync(parentProcessId.Value, stop)
            : Task.CompletedTask;

        try
        {
            try
            {
                await serve(stop.Token);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                // Parent exit or caller cancellation is a normal lifecycle
                // event, not a protocol failure.
            }
        }
        finally
        {
            stop.Cancel();
            try
            {
                await parentMonitor;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
        }
    }

    private async Task ServeClientAsync(
        Stream stream,
        AssetHostDispatcher dispatcher,
        CancellationToken cancellationToken)
    {
        while (!dispatcher.ShutdownRequested && !cancellationToken.IsCancellationRequested)
        {
            byte[]? payload;
            var frameReadStopwatch = Stopwatch.StartNew();
            try
            {
                payload = await NamedPipeFrameProtocol.ReadFrameAsync(stream, cancellationToken);
                frameReadStopwatch.Stop();
            }
            catch (AssetHostFrameException exception)
            {
                // The header is still trustworthy for zero/oversize frames,
                // so a structured error can be sent before closing. A
                // truncated header/payload cannot safely be framed.
                if (exception.CanRespond)
                {
                    var frameErrorResponse = AssetHostResponse.Fail(
                        string.Empty,
                        null,
                        exception.Code,
                        exception.Message);
                    try
                    {
                        await NamedPipeFrameProtocol.WriteJsonFrameAsync(stream, frameErrorResponse, cancellationToken);
                    }
                    catch (Exception writeException) when (IsDisconnect(writeException))
                    {
                    }
                }
                break;
            }
            catch (Exception exception) when (IsDisconnect(exception))
            {
                // Pipes and sockets may report a peer disconnect (including a
                // reset) as an exception instead of an EOF read.
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            if (payload == null)
                break;

            var processingStopwatch = Stopwatch.StartNew();
            var dispatchStopwatch = Stopwatch.StartNew();
            AssetHostResponse response;
            try
            {
                var json = StrictUtf8.GetString(payload);
                response = dispatcher.Dispatch(json);
            }
            catch (Exception exception)
            {
                // UTF-8 replacement and JSON errors are request-local. Keep
                // the connection alive unless the framing itself failed.
                response = AssetHostResponse.Fail(
                    string.Empty,
                    null,
                    "MalformedRequest",
                    "The request could not be processed.",
                    exception.Message);
            }
            dispatchStopwatch.Stop();

            var responseWriteStopwatch = Stopwatch.StartNew();
            try
            {
                await NamedPipeFrameProtocol.WriteJsonFrameAsync(stream, response, cancellationToken);
                responseWriteStopwatch.Stop();
                processingStopwatch.Stop();
                _logger.Debug(
                    "Asset host pipe request served: requestId={RequestId}, command={Command}, success={Success}, requestBytes={RequestBytes}, frameRead={FrameReadMs}ms, dispatch={DispatchMs}ms, responseWrite={ResponseWriteMs}ms, processing={ProcessingMs}ms",
                    response.RequestId,
                    response.Command ?? "unknown",
                    response.Success,
                    payload.Length,
                    frameReadStopwatch.ElapsedMilliseconds,
                    dispatchStopwatch.ElapsedMilliseconds,
                    responseWriteStopwatch.ElapsedMilliseconds,
                    processingStopwatch.ElapsedMilliseconds);
            }
            catch (Exception exception) when (IsDisconnect(exception))
            {
                // Client disconnected. The using scope disposes the runtime
                // through AssetHostDispatcher and ends this one-client host.
                break;
            }
        }
    }

    private static bool IsDisconnect(Exception exception)
        => exception is IOException or SocketException;

    private static async Task MonitorParentAsync(int parentProcessId, CancellationTokenSource stop)
    {
        try
        {
            using var parent = Process.GetProcessById(parentProcessId);
            await parent.WaitForExitAsync(stop.Token);
            if (!stop.IsCancellationRequested)
                stop.Cancel();
        }
        catch (ArgumentException)
        {
            // The parent was already gone before the monitor started.
            if (!stop.IsCancellationRequested)
                stop.Cancel();
        }
        catch (InvalidOperationException)
        {
            if (!stop.IsCancellationRequested)
                stop.Cancel();
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    private static void ValidatePipeName(string pipeName)
    {
        if (string.IsNullOrWhiteSpace(pipeName))
            throw new ArgumentException("A pipe name is required.", nameof(pipeName));
        if (pipeName.Contains(Path.DirectorySeparatorChar)
            || pipeName.Contains(Path.AltDirectorySeparatorChar)
            || pipeName.Contains('\0'))
        {
            throw new ArgumentException("The pipe name must be a simple local name.", nameof(pipeName));
        }
    }
}
