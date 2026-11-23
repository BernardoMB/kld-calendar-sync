using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Extensions.Logging;

namespace KldSync.Core.Ipc;

/// <summary>Named pipe server (service side). ACL: SYSTEM + Administrators full, interactive users read/write.</summary>
public sealed class PipeServer
{
    private readonly Func<PipeMessage, CancellationToken, Task<PipeMessage>> _handler;
    private readonly ILogger _log;
    private sealed class Conn(Stream s) { public Stream S { get; } = s; public SemaphoreSlim Lock { get; } = new(1, 1); }
    private readonly ConcurrentDictionary<Guid, Conn> _clients = new();

    public PipeServer(Func<PipeMessage, CancellationToken, Task<PipeMessage>> handler, ILogger log)
    {
        _handler = handler;
        _log = log;
    }

    public static PipeSecurity CreateSecurity()
    {
        var sec = new PipeSecurity();
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return sec;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var security = CreateSecurity();
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = NamedPipeServerStreamAcl.Create(AppPaths.PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
                await pipe.WaitForConnectionAsync(ct);
                var connected = pipe;
                pipe = null;
                _ = Task.Run(() => HandleClientAsync(connected, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _log.LogError(ex, "Pipe server error");
                pipe?.Dispose();
                await Task.Delay(1000, ct).ContinueWith(_ => { }, TaskScheduler.Default);
            }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        await using var pipeScope = pipe;
        var reader = new StreamReader(pipe, new UTF8Encoding(false));
        var conn = new Conn(pipe);
        _clients[id] = conn;
        try
        {
            while (!ct.IsCancellationRequested && pipe.IsConnected)
            {
                var line = await reader.ReadLineAsync(ct);
                if (line is null) break;
                var req = PipeMessage.Parse(line);
                if (req is null) continue;
                PipeMessage resp;
                try { resp = await _handler(req, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.LogError(ex, "Pipe request {Type} failed", req.Type);
                    resp = new PipeMessage { Ok = false, Error = ex.Message };
                }
                resp.Type = MessageTypes.Response;
                resp.Id = req.Id;
                await WriteAsync(conn, resp);
            }
        }
        catch (IOException) { }
        catch (OperationCanceledException) { }
        finally { _clients.TryRemove(id, out _); }
    }

    private static async Task WriteAsync(Conn c, PipeMessage m)
    {
        var bytes = Encoding.UTF8.GetBytes(m.Serialize() + "\n");
        await c.Lock.WaitAsync();
        try
        {
            await c.S.WriteAsync(bytes);
            await c.S.FlushAsync();
        }
        finally { c.Lock.Release(); }
    }

    /// <summary>Pushes StatusChanged to every connected tray.</summary>
    public void Broadcast(ServiceStatus status)
    {
        var msg = new PipeMessage { Type = MessageTypes.StatusChanged, Status = status };
        foreach (var (id, w) in _clients)
        {
            _ = Task.Run(async () =>
            {
                try { await WriteAsync(w, msg); }
                catch (Exception) { _clients.TryRemove(id, out var _); }
            });
        }
    }
}
