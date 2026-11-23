using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;

namespace KldSync.Core.Ipc;

/// <summary>Tray side of the pipe. Reconnects on demand; StatusChanged pushes are raised as events.</summary>
public sealed class PipeClient : IDisposable
{
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<PipeMessage>> _pending = new();
    private NamedPipeClientStream? _pipe;
    private StreamWriter? _writer;
    private CancellationTokenSource? _readCts;

    public event Action<ServiceStatus>? StatusChanged;
    public event Action? Disconnected;

    public bool IsConnected => _pipe?.IsConnected == true;

    public async Task<bool> EnsureConnectedAsync(int timeoutMs = 2000)
    {
        if (IsConnected) return true;
        await _connectLock.WaitAsync();
        try
        {
            if (IsConnected) return true;
            Cleanup();
            var pipe = new NamedPipeClientStream(".", AppPaths.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            try { await pipe.ConnectAsync(timeoutMs); }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
            {
                await pipe.DisposeAsync();
                return false;
            }
            _pipe = pipe;
            _writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
            _readCts = new CancellationTokenSource();
            _ = Task.Run(() => ReadLoopAsync(pipe, _readCts.Token));
            return true;
        }
        finally { _connectLock.Release(); }
    }

    private async Task ReadLoopAsync(NamedPipeClientStream pipe, CancellationToken ct)
    {
        var reader = new StreamReader(pipe, new UTF8Encoding(false));
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct);
                if (line is null) break;
                var msg = PipeMessage.Parse(line);
                if (msg is null) continue;
                if (msg.Type == MessageTypes.StatusChanged && msg.Status is not null) StatusChanged?.Invoke(msg.Status);
                else if (msg.Id is not null && _pending.TryRemove(msg.Id, out var tcs)) tcs.TrySetResult(msg);
            }
        }
        catch (Exception) { /* disconnected */ }
        foreach (var (k, tcs) in _pending) if (_pending.TryRemove(k, out _)) tcs.TrySetException(new IOException("Service disconnected"));
        Disconnected?.Invoke();
    }

    /// <summary>Sends a request and waits for its response. Throws IOException if the service is not reachable.</summary>
    public async Task<PipeMessage> SendAsync(string type, TimeSpan? timeout = null)
    {
        if (!await EnsureConnectedAsync()) throw new IOException("The KLD Calendar Sync service is not running.");
        var id = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<PipeMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        var line = new PipeMessage { Type = type, Id = id }.Serialize() + "\n";
        try
        {
            await _pipe!.WriteAsync(Encoding.UTF8.GetBytes(line));
            await _pipe.FlushAsync();
        }
        catch (Exception ex)
        {
            _pending.TryRemove(id, out _);
            Cleanup();
            throw new IOException("The KLD Calendar Sync service is not reachable.", ex);
        }
        var done = await Task.WhenAny(tcs.Task, Task.Delay(timeout ?? TimeSpan.FromSeconds(30)));
        if (done != tcs.Task)
        {
            _pending.TryRemove(id, out _);
            throw new TimeoutException($"No answer from the service for {type}.");
        }
        return await tcs.Task;
    }

    private void Cleanup()
    {
        _readCts?.Cancel();
        _writer = null;
        try { _pipe?.Dispose(); } catch (IOException) { }
        _pipe = null;
    }

    public void Dispose() => Cleanup();
}
