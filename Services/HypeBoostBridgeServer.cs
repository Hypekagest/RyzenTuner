using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace RyzenTuner.Services;

public sealed class HypeBoostBridgeRequest
{
    public int ProtocolVersion { get; set; } = 1;
    public string Action { get; set; } = string.Empty;
    public string GameName { get; set; } = string.Empty;
    public bool EnableCpuProfile { get; set; } = true;
    public bool EnableGpuProfile { get; set; } = true;
    public string SourceApp { get; set; } = string.Empty;
    public string SourceVersion { get; set; } = string.Empty;
}

public sealed class HypeBoostBridgeResponse
{
    public bool Success { get; set; }
    public bool Reachable { get; set; } = true;
    public string ServerApp { get; set; } = "RyzenTuner Pure";
    public string ServerVersion { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public bool CpuProfileApplied { get; set; }
    public bool GpuProfileApplied { get; set; }
}

/// <summary>
/// Strictly opt-in local Named Pipe IPC server allowing companion app HypeBoost v4.1+ to trigger
/// RyzenTuner Pure CPU/GPU gaming profiles on Boost (ENGAGE_GAMING) and restore desktop profiles
/// on Restore (DISENGAGE_GAMING), plus health-check via PING.
/// Security: restricted via PipeOptions.CurrentUserOnly to the current Windows user SID only.
/// Zero background threads or pipes are created while EnableHypeBoostIpcServer is false.
/// </summary>
public sealed class HypeBoostBridgeServer : IDisposable
{
    public const string DefaultPipeName = "HypeBoost_RyzenTuner_IPC_v1";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    private readonly string _pipeName;
    private readonly Func<HypeBoostBridgeRequest, HypeBoostBridgeResponse> _handler;
    private readonly object _sync = new();
    private CancellationTokenSource? _cts;
    private Task? _listenTask;
    private bool _disposed;

    public bool IsRunning
    {
        get { lock (_sync) return _cts != null && !_cts.IsCancellationRequested; }
    }

    public HypeBoostBridgeServer(
        Func<HypeBoostBridgeRequest, HypeBoostBridgeResponse> handler,
        string pipeName = DefaultPipeName)
    {
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? DefaultPipeName : pipeName;
    }

    public void Start()
    {
        lock (_sync)
        {
            if (_disposed || _cts != null) return;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _listenTask = Task.Run(() => ListenLoopAsync(token), token);
        }
    }

    public void Stop()
    {
        CancellationTokenSource? toCancel;
        Task? toWait;
        lock (_sync)
        {
            toCancel = _cts;
            toWait = _listenTask;
            _cts = null;
            _listenTask = null;
        }

        if (toCancel != null)
        {
            try { toCancel.Cancel(); } catch { }
            try { toWait?.Wait(TimeSpan.FromMilliseconds(400)); } catch { }
            try { toCancel.Dispose(); } catch { }
        }
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool IsTokenRestricted(IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle,
        int tokenInformationClass,
        out int tokenInformation,
        int tokenInformationLength,
        out int returnLength);

    private static PipeOptions ResolvePipeOptions()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            if (id.Token != IntPtr.Zero)
            {
                if (IsTokenRestricted(id.Token))
                    return PipeOptions.Asynchronous;

                // TokenIsAppContainer = 29: AppContainer/sandbox tokens require inheriting the token's own Default DACL
                if (GetTokenInformation(id.Token, 29, out int isAppContainer, sizeof(int), out _) && isAppContainer != 0)
                    return PipeOptions.Asynchronous;
            }
        }
        catch { }
        return PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        var pipeOpts = ResolvePipeOptions();
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 4,
                    PipeTransmissionMode.Byte,
                    pipeOpts,
                    4096,
                    4096);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                using var ioCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                ioCts.CancelAfter(TimeSpan.FromMilliseconds(2500));

                using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 2048, leaveOpen: true);
                string? rawLine = await reader.ReadLineAsync(ioCts.Token).ConfigureAwait(false);

                HypeBoostBridgeResponse response;
                if (string.IsNullOrWhiteSpace(rawLine))
                {
                    response = new HypeBoostBridgeResponse { Success = false, Message = "Richiesta IPC vuota." };
                }
                else
                {
                    var req = JsonSerializer.Deserialize<HypeBoostBridgeRequest>(rawLine, JsonOptions);
                    if (req == null || string.IsNullOrWhiteSpace(req.Action))
                    {
                        response = new HypeBoostBridgeResponse { Success = false, Message = "Payload JSON non valido." };
                    }
                    else
                    {
                        try
                        {
                            response = _handler(req);
                        }
                        catch (Exception ex)
                        {
                            response = new HypeBoostBridgeResponse
                            {
                                Success = false,
                                Message = $"Errore esecuzione comando {req.Action}: {ex.Message}"
                            };
                        }
                    }
                }

                string json = JsonSerializer.Serialize(response, JsonOptions);
                byte[] bytes = Encoding.UTF8.GetBytes(json + "\n");
                await server.WriteAsync(bytes, 0, bytes.Length, ioCts.Token).ConfigureAwait(false);
                await server.FlushAsync(ioCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                if (!ct.IsCancellationRequested)
                {
                    try { await Task.Delay(150, ct).ConfigureAwait(false); } catch { break; }
                }
            }
            finally
            {
                if (server != null)
                {
                    try { if (server.IsConnected) server.Disconnect(); } catch { }
                    try { server.Dispose(); } catch { }
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Stop();
    }
}
