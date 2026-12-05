using System.IO.Pipes;
using System.Security.Principal;

namespace FreedomInstaller.Core;

public enum InstanceStartResult { Started, Cancelled, Busy, Unavailable }

/// <summary>One desktop installer may use the machine at a time, across versions and login sessions.</summary>
public sealed class InstallerSingleInstance : IDisposable
{
    private readonly string _name;
    private readonly TimeSpan _timeout;
    private readonly Guid _ownerId = Guid.NewGuid();
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _mutexWorker;
    private Task? _listener;
    private Func<CancellationToken, Task<bool>>? _requestClose;
    private bool _disposed;

    public InstallerSingleInstance() : this("ArmadaOS.Freedom.Installer") { }

    internal InstallerSingleInstance(string instanceName, TimeSpan? timeout = null)
    {
        _name = instanceName;
        _timeout = timeout ?? TimeSpan.FromSeconds(12);
    }

    /// <summary>Call on the UI thread before creating the main window or initializing installer services.</summary>
    public async Task<InstanceStartResult> EnterAsync(Func<Task<bool>> confirmReplace, bool waitForPreviousExit = false)
    {
        if (await TryAcquireAsync(waitForPreviousExit ? _timeout : TimeSpan.Zero))
            return InstanceStartResult.Started;
        if (waitForPreviousExit)
            return InstanceStartResult.Unavailable;

        // Remember which process the choice applies to. A delayed click must not close its successor.
        var target = new byte[16];
        bool identified = await ExchangeAsync(Guid.Empty, target);
        var owner = new Guid(target);
        if (!await confirmReplace())
            return InstanceStartResult.Cancelled;

        if (identified && owner != Guid.Empty)
        {
            var response = new byte[1];
            if (await ExchangeAsync(owner, response))
            {
                if (response[0] == Busy) return InstanceStartResult.Busy;
                if (response[0] != Closing) return InstanceStartResult.Unavailable;
            }
        }
        // An acknowledged close may still be cleaning up. It can also exit before writing its reply.
        return await TryAcquireAsync(identified ? _timeout : TimeSpan.Zero)
            ? InstanceStartResult.Started : InstanceStartResult.Unavailable;
    }

    private const byte Busy = 0;
    private const byte Closing = 1;
    private const byte OwnerChanged = 2;

    private Task<bool> TryAcquireAsync(TimeSpan wait)
    {
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Named mutex ownership belongs to a thread. Keep that thread until shutdown, independently
        // of UI continuations and of which thread disposes the application lifetime.
        _mutexWorker = Task.Factory.StartNew(() =>
        {
            try
            {
                var options = new NamedWaitHandleOptions { CurrentUserOnly = false, CurrentSessionOnly = false };
                using var mutex = new Mutex(false, _name, options);
                bool acquired;
                try { acquired = mutex.WaitOne(wait); }
                catch (AbandonedMutexException) { acquired = true; }
                if (acquired) _listener = ServeAsync(_shutdown.Token);
                ready.TrySetResult(acquired);
                if (!acquired) return;
                try { _shutdown.Token.WaitHandle.WaitOne(); }
                finally { mutex.ReleaseMutex(); }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
            {
                ready.TrySetResult(false);
            }
            catch (Exception ex)
            {
                ready.TrySetException(ex);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        return ready.Task;
    }

    /// <summary>The running installer's callback owns the decision to accept a normal window close.</summary>
    public void Listen(Func<CancellationToken, Task<bool>> requestClose) => Volatile.Write(ref _requestClose, requestClose);

    private async Task ServeAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(_name, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                // Keep the listening endpoint across clients. On Unix, disposing it after an
                // identity lookup can drop the very next connection from the accept queue.
                while (!token.IsCancellationRequested)
                {
                    await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                    try
                    {
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                        deadline.CancelAfter(_timeout);
                        await ServeClientAsync(pipe, deadline.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or OperationCanceledException)
                    {
                        // A contender may close its prompt or leave while we are responding.
                    }
                    finally { pipe.Disconnect(); }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                // A contender can quit at any point, or lack access to this account's IPC endpoint.
                await Task.Delay(75, token).ConfigureAwait(false);
            }
        }
    }

    private async Task ServeClientAsync(NamedPipeServerStream pipe, CancellationToken token)
    {
        var request = new byte[16];
        await pipe.ReadExactlyAsync(request, token).ConfigureAwait(false);
        var owner = new Guid(request);
        if (owner == Guid.Empty)
        {
            await pipe.WriteAsync(_ownerId.ToByteArray(), token).ConfigureAwait(false);
        }
        else
        {
            byte status = OwnerChanged;
            if (owner == _ownerId)
            {
                await RespondToCloseRequestAsync(pipe, token).ConfigureAwait(false);
                return;
            }
            await pipe.WriteAsync(new byte[] { status }, token).ConfigureAwait(false);
        }
        // The client disposes its pipe after reading the reply. In particular, Windows
        // can discard buffered reply bytes if we call Disconnect before that point.
        await pipe.ReadAsync(request.AsMemory(0, 1), token).ConfigureAwait(false);
    }

    private async Task RespondToCloseRequestAsync(NamedPipeServerStream pipe, CancellationToken deadline)
    {
        // The UI may be blocked while this request is queued. Revoke it when the client leaves
        // or the request expires, and have the UI check the lease before closing the window.
        using var lease = CancellationTokenSource.CreateLinkedTokenSource(deadline);
        Task peerDone = WatchClosePeerAsync(pipe, lease);
        try
        {
            var requestClose = Volatile.Read(ref _requestClose);
            lease.Token.ThrowIfCancellationRequested();
            bool accepted = requestClose is not null
                && await requestClose(lease.Token).WaitAsync(lease.Token).ConfigureAwait(false);
            await pipe.WriteAsync(new byte[] { accepted ? Closing : Busy }, lease.Token).ConfigureAwait(false);
            await peerDone.ConfigureAwait(false);
        }
        finally
        {
            lease.Cancel();
            await peerDone.ConfigureAwait(false);
        }
    }

    private static async Task WatchClosePeerAsync(NamedPipeServerStream pipe, CancellationTokenSource lease)
    {
        try
        {
            // No additional request bytes are valid. Normally the peer closes after reading the reply.
            await pipe.ReadAsync(new byte[1].AsMemory(), lease.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
        }
        finally
        {
            lease.Cancel();
        }
    }

    private async Task<bool> ExchangeAsync(Guid owner, byte[] response)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        timeout.CancelAfter(owner == Guid.Empty && _timeout > TimeSpan.FromSeconds(2) ? TimeSpan.FromSeconds(2) : _timeout);
        try
        {
            using var pipe = new NamedPipeClientStream(".", _name, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
            await pipe.WriteAsync(owner.ToByteArray(), timeout.Token).ConfigureAwait(false);
            await pipe.ReadExactlyAsync(response, timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _shutdown.Cancel();
        // The IPC callback can itself be closing the UI. Only the mutex worker is safe to join here.
        _mutexWorker?.GetAwaiter().GetResult();
        if (_listener is null) _shutdown.Dispose();
        else _ = _listener.ContinueWith(_ => _shutdown.Dispose(), TaskScheduler.Default);
    }
}
