using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace OpenBackupManager.Core.Protocol;

/// <summary>A connection to the engine for a home. Calls can overlap, each answered by its own id</summary>
public sealed class EngineClient : IDisposable
{
    private readonly NamedPipeClientStream _pipe;
    private readonly StreamReader _reader;
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<RpcResponse>> _waiting = new();
    private int _lastId;

    private EngineClient(NamedPipeClientStream pipe)
    {
        _pipe = pipe;
        _reader = new StreamReader(pipe, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        Closed = ReadAsync();
    }

    // Completes once the connection ends, such as when the engine stops or crashes
    public Task Closed { get; }

    // Long enough for an engine that's just starting
    private static readonly TimeSpan StartingTimeout = TimeSpan.FromSeconds(2);

    // For calls the engine answers at once, so one that's paused or stuck doesn't leave its caller waiting with no word
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(5);

    public static Task<EngineClient?> ConnectAsync(AppPaths paths, CancellationToken cancellationToken) =>
        ConnectAsync(paths, StartingTimeout, cancellationToken);

    // Null if no engine is running. Finding that out takes the whole timeout, because one may be starting
    public static async Task<EngineClient?> ConnectAsync(AppPaths paths, TimeSpan timeout, CancellationToken cancellationToken)
    {
        // .NET's check on Windows expects the pipe to belong to whoever owns what this process makes. When it's
        // elevated, that's Administrators rather than the user, so obm in an admin terminal couldn't reach the engine
        // (https://github.com/dotnet/runtime/issues/123903)
        var options = PipeOptions.Asynchronous | (OperatingSystem.IsWindows() ? PipeOptions.None : PipeOptions.CurrentUserOnly);
        var pipe = new NamedPipeClientStream(".", EngineSocket.Name(paths), PipeDirection.InOut, options);
        try
        {
            await pipe.ConnectAsync(timeout, cancellationToken);
            if (OperatingSystem.IsWindows() && !OwnedByThisUser(pipe))
            {
                throw new UnauthorizedAccessException();
            }
        }
        // Thrown for a socket path too long for the OS, where the engine can't have started either
        catch (Exception e) when (e is TimeoutException or ArgumentOutOfRangeException)
        {
            await pipe.DisposeAsync();
            return null;
        }
        catch (UnauthorizedAccessException e)
        {
            await pipe.DisposeAsync();
            throw new EngineException(
                EngineProblem.AnotherUserOrAdmin,
                "The engine running for this home was started by another user or as administrator, so it can't be reached from here",
                e);
        }
        // On macOS and Linux, when something on the way to the socket isn't a folder this user can open
        catch (SocketException e)
        {
            await pipe.DisposeAsync();
            throw new EngineException($"Can't open {EngineSocket.Name(paths)} to reach the engine. Check folder permissions", e);
        }
        catch
        {
            await pipe.DisposeAsync();
            throw;
        }

        var client = new EngineClient(pipe);
        try
        {
            var hello = new HelloParams(EngineProtocol.Version, AppVersion.Current);
            await client.CallAsync(
                EngineProtocol.Hello,
                JsonSerializer.SerializeToElement(hello, ProtocolJson.Default.HelloParams),
                ProtocolJson.Default.HelloResult,
                cancellationToken);
        }
        catch
        {
            client.Dispose();
            throw;
        }

        return client;
    }

    public Task<StatusResult> StatusAsync(CancellationToken cancellationToken) =>
        CallAsync(EngineProtocol.Status, null, ProtocolJson.Default.StatusResult, cancellationToken);

    // Not limited, because the engine answers once it's done. That takes as long as the stores do
    public Task<MigrateSecretsResult> MigrateSecretsAsync(string store, CancellationToken cancellationToken) =>
        CallAsync(
            EngineProtocol.MigrateSecrets,
            JsonSerializer.SerializeToElement(new MigrateSecretsParams(store), ProtocolJson.Default.MigrateSecretsParams),
            ProtocolJson.Default.MigrateSecretsResult,
            cancellationToken,
            limited: false);

    // Not limited, because a store that doesn't answer is waited for, such as Secret Service for 30 s
    public Task<CheckSecretStoresResult> CheckSecretStoresAsync(CancellationToken cancellationToken) =>
        CallAsync(EngineProtocol.CheckSecretStores, null, ProtocolJson.Default.CheckSecretStoresResult, cancellationToken, limited: false);

    public Task<ReloadConfigResult> ReloadConfigAsync(CancellationToken cancellationToken) =>
        CallAsync(EngineProtocol.ReloadConfig, null, ProtocolJson.Default.ReloadConfigResult, cancellationToken);

    public Task<ListRemotesResult> ListRemotesAsync(CancellationToken cancellationToken) =>
        CallAsync(EngineProtocol.ListRemotes, null, ProtocolJson.Default.ListRemotesResult, cancellationToken);

    // Not limited, because the engine answers once the remote's rclone has started, which it waits 30 s for
    public Task<RetryRemoteResult> RetryRemoteAsync(string id, CancellationToken cancellationToken) =>
        CallAsync(
            EngineProtocol.RetryRemote,
            JsonSerializer.SerializeToElement(new RetryRemoteParams(id), ProtocolJson.Default.RetryRemoteParams),
            ProtocolJson.Default.RetryRemoteResult,
            cancellationToken,
            limited: false);

    // Not limited, because the engine answers once the remote's rclone has quit, which can take 4 s
    public Task<RemoveRemoteResult> RemoveRemoteAsync(string id, CancellationToken cancellationToken) =>
        CallAsync(
            EngineProtocol.RemoveRemote,
            JsonSerializer.SerializeToElement(new RemoveRemoteParams(id), ProtocolJson.Default.RemoveRemoteParams),
            ProtocolJson.Default.RemoveRemoteResult,
            cancellationToken,
            limited: false);

    // Not limited, because the engine's first answer waits on starting rclone to ask it
    public Task<ListBackendsResult> ListBackendsAsync(CancellationToken cancellationToken) =>
        CallAsync(EngineProtocol.ListBackends, null, ProtocolJson.Default.ListBackendsResult, cancellationToken, limited: false);

    // Not limited, because a step can wait on a sign-in in the browser. The setup is this connection's and ends with it
    public Task<SetupRemoteResult> SetupRemoteAsync(SetupRemoteParams setup, CancellationToken cancellationToken) =>
        CallAsync(
            EngineProtocol.SetupRemote,
            JsonSerializer.SerializeToElement(setup, ProtocolJson.Default.SetupRemoteParams),
            ProtocolJson.Default.SetupRemoteResult,
            cancellationToken,
            limited: false);

    public Task<SetupStep> AnswerSetupAsync(string id, string answer, CancellationToken cancellationToken) =>
        CallAsync(
            EngineProtocol.AnswerSetup,
            JsonSerializer.SerializeToElement(new AnswerSetupParams(id, answer), ProtocolJson.Default.AnswerSetupParams),
            ProtocolJson.Default.SetupStep,
            cancellationToken,
            limited: false);

    // Not limited, because going back over a sign-in starts another
    public Task<SetupStep> BackSetupAsync(string id, CancellationToken cancellationToken) =>
        CallAsync(
            EngineProtocol.BackSetup,
            JsonSerializer.SerializeToElement(new BackSetupParams(id), ProtocolJson.Default.BackSetupParams),
            ProtocolJson.Default.SetupStep,
            cancellationToken,
            limited: false);

    // Not limited, because a listing takes as long as the remote does
    public Task<ListFoldersResult> ListFoldersAsync(string id, string path, CancellationToken cancellationToken) =>
        CallAsync(
            EngineProtocol.ListFolders,
            JsonSerializer.SerializeToElement(new ListFoldersParams(id, path), ProtocolJson.Default.ListFoldersParams),
            ProtocolJson.Default.ListFoldersResult,
            cancellationToken,
            limited: false);

    // Not limited, because the engine answers once the setup's rclone has stopped, which can take a few seconds
    public Task CancelSetupAsync(string id, CancellationToken cancellationToken) =>
        CallAsync(
            EngineProtocol.CancelSetup,
            JsonSerializer.SerializeToElement(new CancelSetupParams(id), ProtocolJson.Default.CancelSetupParams),
            ProtocolJson.Default.CancelSetupResult,
            cancellationToken,
            limited: false);

    // Returns once the engine has closed the connection. It does that as it stops
    public async Task StopAsync(string reason, CancellationToken cancellationToken)
    {
        await CallAsync(
            EngineProtocol.Stop,
            JsonSerializer.SerializeToElement(new StopParams(reason), ProtocolJson.Default.StopParams),
            ProtocolJson.Default.StopResult,
            cancellationToken);
        await Closed.WaitAsync(cancellationToken);
    }

#if DEBUG
    // Only debug builds of the engine have it
    public Task CrashAsync(string how, CancellationToken cancellationToken) =>
        CallAsync(EngineProtocol.Crash, JsonSerializer.SerializeToElement(new CrashParams(how), ProtocolJson.Default.CrashParams), ProtocolJson.Default.CrashResult, cancellationToken);
#endif

    public void Dispose()
    {
        _pipe.Dispose();
        _reader.Dispose();
        _writing.Dispose();
    }

    // Either way it's this user's: an engine that's elevated too makes its pipe belong to Administrators
    [SupportedOSPlatform("windows")]
    private static bool OwnedByThisUser(NamedPipeClientStream pipe)
    {
        var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
        using var me = WindowsIdentity.GetCurrent();
        return owner == me.User || owner == me.Owner;
    }

    private async Task<TResult> CallAsync<TResult>(
        string method,
        JsonElement? parameters,
        JsonTypeInfo<TResult> resultType,
        CancellationToken callerToken,
        bool limited = true)
        where TResult : class
    {
        using var answering = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        if (limited)
        {
            answering.CancelAfter(AnswerTimeout);
        }

        var cancellationToken = answering.Token;
        var id = Interlocked.Increment(ref _lastId);
        var answer = new TaskCompletionSource<RpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting[id] = answer;
        var sent = false;
        try
        {
            var request = new RpcRequest("2.0", JsonSerializer.SerializeToElement(id, ProtocolJson.Default.Int32), method, parameters);
            await _writing.WaitAsync(cancellationToken);
            try
            {
                // Not flushed: a pipe doesn't buffer, and flushing only checks it's open, which it may not be once the
                // engine has answered stop
                await _pipe.WriteAsync(EngineProtocol.Line(request, ProtocolJson.Default.RpcRequest), cancellationToken);
                sent = true;
            }
            catch (IOException e)
            {
                throw new EngineException("The engine closed the connection", e);
            }
            finally
            {
                _writing.Release();
            }

            // The connection may have ended before this call was waiting, so its end wasn't passed on to it
            await Task.WhenAny(answer.Task, Closed).WaitAsync(cancellationToken);
            var response = answer.Task.IsCompleted ? await answer.Task : throw new EngineException("The engine closed the connection");
            if (response.Error is { } error)
            {
                throw error.Code switch
                {
                    RpcError.ProtocolMismatch => new EngineException(EngineProblem.AnotherVersion, error.Message),
                    RpcError.NoConfigPassword => new EngineException(EngineProblem.NoConfigPassword, error.Message),
                    _ => new EngineException(error.Message),
                };
            }

            return response.Result is { } result && result.Deserialize(resultType) is { } value
                ? value
                : throw new EngineException($"The engine didn't answer {method}");
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested && sent)
        {
            await CancelAsync(id);
            throw;
        }
        catch (OperationCanceledException e) when (!callerToken.IsCancellationRequested)
        {
            throw new EngineException(
                "The engine accepted the connection but didn't answer. It may be paused or stuck. Restarting it may help",
                e);
        }
        finally
        {
            _waiting.TryRemove(id, out _);
        }
    }

    // So the engine stops working on a call its caller gave up on, such as a sign-in someone cancelled
    private async Task CancelAsync(int id)
    {
        var parameters = new CancelRequestParams(JsonSerializer.SerializeToElement(id, ProtocolJson.Default.Int32));
        var notification = new RpcRequest(
            "2.0",
            Method: EngineProtocol.CancelRequest,
            Params: JsonSerializer.SerializeToElement(parameters, ProtocolJson.Default.CancelRequestParams));
        await _writing.WaitAsync();
        try
        {
            await _pipe.WriteAsync(EngineProtocol.Line(notification, ProtocolJson.Default.RpcRequest));
        }
        catch (IOException)
        {
            // The engine's gone, and the call with it
        }
        finally
        {
            _writing.Release();
        }
    }

    // Hands each reply to the call with its id. Whatever ends the connection, every call still waiting is told
    private async Task ReadAsync()
    {
        try
        {
            while (await _reader.ReadLineAsync() is { } line)
            {
                var response = JsonSerializer.Deserialize(line, ProtocolJson.Default.RpcResponse);
                if (response?.Id is { ValueKind: JsonValueKind.Number } id && id.TryGetInt32(out var number) && _waiting.TryGetValue(number, out var answer))
                {
                    answer.TrySetResult(response);
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or JsonException)
        {
        }

        foreach (var answer in _waiting.Values)
        {
            answer.TrySetException(new EngineException("The engine closed the connection"));
        }
    }
}
