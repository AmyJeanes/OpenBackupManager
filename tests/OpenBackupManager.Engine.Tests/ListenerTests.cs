using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Hosting;
using OpenBackupManager.Core;
using OpenBackupManager.Core.Protocol;

namespace OpenBackupManager.Engine.Tests;

public class ListenerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private AppPaths _home = null!;
    private IHost? _engine;

    [SetUp]
    public void SetUp() => _home = AppPaths.InHome(Path.Combine(Path.GetTempPath(), "obm-engine-" + Guid.NewGuid().ToString("N")[..8]));

    [TearDown]
    public async Task TearDown()
    {
        if (_engine is not null)
        {
            await _engine.StopAsync();
            _engine.Dispose();
            _engine = null;
        }

        if (Directory.Exists(_home.State))
        {
            Directory.Delete(_home.State, recursive: true);
        }
    }

    [Test]
    public async Task Status_DescribesTheEngine()
    {
        var before = DateTimeOffset.UtcNow;
        await StartAsync();

        using var client = await ConnectAsync();
        var status = await client.StatusAsync(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(status.Version, Is.EqualTo(AppVersion.Current));
            Assert.That(status.ProcessId, Is.EqualTo(Environment.ProcessId));
            Assert.That(status.Started, Is.InRange(before, DateTimeOffset.UtcNow));
            Assert.That(status.Config, Is.EqualTo(_home.Config));
            Assert.That(status.State, Is.EqualTo(_home.State));
            Assert.That(status.StartedBy, Is.EqualTo(EngineStarter.Other));
        }
    }

    [TestCase(EngineStarter.App)]
    [TestCase(EngineStarter.Service)]
    public async Task Status_SaysWhoStartedIt(EngineStarter startedBy)
    {
        await StartAsync(startedBy);

        using var client = await ConnectAsync();

        Assert.That((await client.StatusAsync(CancellationToken.None)).StartedBy, Is.EqualTo(startedBy));
    }

    [Test]
    public async Task Stop_StopsTheEngine_AndLogsWhy()
    {
        // Run the same as obmd. Only that stops when the engine asks to
        var running = EngineHost.Build(_home).RunAsync();
        using var client = await ConnectAsync();

        await client.StopAsync("the test asked", CancellationToken.None);

        Assert.That(async () => await running.WaitAsync(Timeout), Throws.Nothing);
        Assert.That(File.ReadAllText(Directory.GetFiles(_home.Logs, "engine-*.log").Single()), Does.Contain("Stopping because the test asked"));
    }

    [Test]
    public async Task AStopMissingItsReason_IsInvalid()
    {
        await StartAsync();
        using var raw = await RawAsync();
        await raw.HelloAsync();

        var response = await raw.SendAsync("""{"jsonrpc":"2.0","id":2,"method":"stop"}""");

        Assert.That(response.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(RpcError.InvalidParams));
    }

    // As FileStore says, rather than the connection closing with no answer and stopping then failing
    [Test]
    public async Task ACallThatFails_SaysWhy_AndTheEngineStillStops()
    {
        Directory.CreateDirectory(_home.State);
        await File.WriteAllTextAsync(Path.Combine(_home.State, "secrets.json"), "{\"rclone-config\": \"x\",}");
        var running = EngineHost.Build(_home).RunAsync();
        using var client = await ConnectAsync();

        Assert.That(() => client.MigrateSecretsAsync("file", CancellationToken.None), Throws.TypeOf<EngineException>().With.Message.Contains("isn't valid JSON"));
        await client.StopAsync("the test asked", CancellationToken.None);

        Assert.That(async () => await running.WaitAsync(Timeout), Throws.Nothing);
    }

    [Test]
    public async Task Closed_WhenTheEngineStops()
    {
        await StartAsync();
        using var client = await ConnectAsync();

        await _engine!.StopAsync();

        Assert.That(async () => await client.Closed.WaitAsync(Timeout), Throws.Nothing);
    }

    [Test]
    public async Task ACall_OnceTheEngineHasStopped_SaysSo()
    {
        await StartAsync();
        using var client = await ConnectAsync();
        await _engine!.StopAsync();
        await client.Closed.WaitAsync(Timeout);

        Assert.That(() => client.StatusAsync(CancellationToken.None), Throws.TypeOf<EngineException>());
    }

    [Test]
    public async Task OverlappingCalls_EachGetTheirOwnAnswer()
    {
        await StartAsync();
        using var client = await ConnectAsync();

        var statuses = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => client.StatusAsync(CancellationToken.None)));

        Assert.That(statuses.Select(s => s.ProcessId), Is.All.EqualTo(Environment.ProcessId));
    }

    // From a fake engine, because the real one answers in the order sent. It reads every call first, then answers them
    // in neither that order nor its reverse
    [Test]
    public async Task OverlappingCalls_EachGetTheirOwnAnswer_InWhateverOrderItComes()
    {
        string[] stores = ["a", "b", "c", "d"];
        Directory.CreateDirectory(RunFolder.Path(_home));
        using var engine = new NamedPipeServerStream(EngineSocket.Name(_home), PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var answering = AnswerInOrderAsync(engine, [1, 3, 0, 2]);
        using var client = await ConnectAsync();

        var results = await Task.WhenAll(stores.Select(store => client.MigrateSecretsAsync(store, CancellationToken.None))).WaitAsync(Timeout);
        await answering;

        Assert.That(results.Select(r => r.File), Is.EqualTo(stores));
    }

    [Test]
    public async Task SeveralClients_AtOnce()
    {
        await StartAsync();

        var clients = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => ConnectAsync()));
        try
        {
            var statuses = await Task.WhenAll(clients.Select(c => c.StatusAsync(CancellationToken.None)));

            Assert.That(statuses.Select(s => s.ProcessId), Is.All.EqualTo(Environment.ProcessId));
        }
        finally
        {
            foreach (var client in clients)
            {
                client.Dispose();
            }
        }
    }

    [Test]
    public async Task AClientThatLeaves_DoesntStopOthers()
    {
        await StartAsync();

        (await ConnectAsync()).Dispose();
        using var client = await ConnectAsync();

        Assert.That(await client.StatusAsync(CancellationToken.None), Is.Not.Null);
    }

    [Test]
    public async Task NoEngine_IsNotRunning()
    {
        using var client = await EngineClient.ConnectAsync(_home, TimeSpan.FromMilliseconds(500), CancellationToken.None);

        Assert.That(client, Is.Null);
    }

    [Test]
    public async Task AnotherProtocol_IsRefused()
    {
        await StartAsync();
        using var raw = await RawAsync();

        var response = await raw.SendAsync("""{"jsonrpc":"2.0","id":1,"method":"hello","params":{"protocol":999,"version":"9.9.9"}}""");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(RpcError.ProtocolMismatch));
            Assert.That(response.GetProperty("error").GetProperty("message").GetString(), Does.Contain("9.9.9").And.Contain(AppVersion.Current));
            Assert.That(await raw.ReadLineAsync(), Is.Null, "The engine closes the connection");
        }
    }

    // The message is the engine's, in English, for obm. The app words it itself from the problem
    [Test]
    public async Task AnEngineOfAnotherProtocol_IsAnotherVersion()
    {
        Directory.CreateDirectory(RunFolder.Path(_home));
        using var engine = new NamedPipeServerStream(EngineSocket.Name(_home), PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var refusing = RefuseAsync(engine, "The engine running is version 9.9.9");

        var e = await Assert.ThrowsAsync<EngineException>(() => ConnectAsync());
        await refusing;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(e.Problem, Is.EqualTo(EngineProblem.AnotherVersion));
            Assert.That(e.Message, Is.EqualTo("The engine running is version 9.9.9"));
        }
    }

    [Test]
    public async Task AnythingBeforeHello_IsRefused()
    {
        await StartAsync();
        using var raw = await RawAsync();

        var response = await raw.SendAsync("""{"jsonrpc":"2.0","id":1,"method":"status"}""");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(RpcError.HelloFirst));
            Assert.That(await raw.ReadLineAsync(), Is.Null, "The engine closes the connection");
        }
    }

    [TestCase("not json", RpcError.ParseError)]
    [TestCase("""{"id":2,"method":"status"}""", RpcError.InvalidRequest)]
    [TestCase("""{"jsonrpc":"2.0","id":2,"method":"nothing"}""", RpcError.MethodNotFound)]
    public async Task ABadRequest_IsAnsweredWithAnError_AndTheConnectionGoesOn(string request, int code)
    {
        await StartAsync();
        using var raw = await RawAsync();
        await raw.HelloAsync();

        var response = await raw.SendAsync(request);
        var status = await raw.SendAsync("""{"jsonrpc":"2.0","id":3,"method":"status"}""");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(code));
            Assert.That(status.GetProperty("result").GetProperty("processId").GetInt32(), Is.EqualTo(Environment.ProcessId));
        }
    }

    [Test]
    public async Task AHelloMissingItsVersion_IsInvalid()
    {
        await StartAsync();
        using var raw = await RawAsync();

        var response = await raw.SendAsync("""{"jsonrpc":"2.0","id":1,"method":"hello","params":{"protocol":1}}""");

        Assert.That(response.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(RpcError.InvalidParams));
    }

    [Test]
    public async Task ARequestsId_IsSentBack()
    {
        await StartAsync();
        using var raw = await RawAsync();

        var response = await raw.SendAsync(
            $$$"""{"jsonrpc":"2.0","id":"abc","method":"hello","params":{"protocol":{{{EngineProtocol.Version}}},"version":"x"}}""");

        Assert.That(response.GetProperty("id").GetString(), Is.EqualTo("abc"));
    }

    [Test]
    public async Task Stopping_ClosesEachConnection()
    {
        await StartAsync();
        using var raw = await RawAsync();
        await raw.HelloAsync();

        await _engine!.StopAsync();

        Assert.That(await raw.ReadLineAsync(), Is.Null);
    }

    [Test]
    [Platform(Exclude = "Win")]
    [UnsupportedOSPlatform("windows")]
    public async Task TheSocketsFolder_IsPrivate()
    {
        Directory.CreateDirectory(RunFolder.Path(_home));
        File.SetUnixFileMode(RunFolder.Path(_home), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

        await StartAsync();

        Assert.That(File.GetUnixFileMode(RunFolder.Path(_home)), Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute));
    }

    [Test]
    [Platform(Exclude = "Win")]
    public async Task ASocketLeftBehind_IsReplaced()
    {
        Directory.CreateDirectory(RunFolder.Path(_home));
        await File.WriteAllTextAsync(EngineSocket.Name(_home), "");

        await StartAsync();

        using var client = await ConnectAsync();
        Assert.That(await client.StatusAsync(CancellationToken.None), Is.Not.Null);
    }

    [Test]
    [Platform(Exclude = "Win")]
    public async Task Stopping_RemovesTheSocket()
    {
        await StartAsync();

        await _engine!.StopAsync();

        Assert.That(File.Exists(EngineSocket.Name(_home)), Is.False);
    }

    // With room for engine.sock, but not the longest name its run folder allows, which on Windows holds only rcds'
    [Test]
    public async Task AHomeTooLongForItsSockets_SaysWhy()
    {
        var home = _home.State;
        _home = Enumerable.Range(0, 200).Select(n => AppPaths.InHome(home + new string('x', n)))
            .First(paths => !Fits(Path.Combine(RunFolder.Path(paths), new string('x', 16))));
        Assert.That(Fits(Path.Combine(RunFolder.Path(_home), "engine.sock")), "engine.sock alone would fit");

        var e = await Assert.ThrowsAsync<EngineException>(() => StartAsync());

        Assert.That(e.Message, Does.Contain("--home"));
    }

    // As a cancelled obm or the app quitting can. On Windows, that breaks the pipe the engine is about to wait on
    [Test]
    public async Task ClientsLeavingAsTheyConnect_DontStopItListening()
    {
        await StartAsync();

        // On threads of their own, because connecting blocks its thread on Windows. With the engine in this process
        // too, blocking the thread pool would hold it up rather than test it
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Factory.StartNew(() =>
        {
            for (var i = 0; i < 250; i++)
            {
                using var pipe = new NamedPipeClientStream(".", EngineSocket.Name(_home), PipeDirection.InOut);
                pipe.Connect(Timeout);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));

        using var client = await ConnectAsync();
        Assert.That(await client.StatusAsync(CancellationToken.None), Is.Not.Null);
    }

    [Test]
    [Platform("Win")]
    public async Task APipeAlreadyThere_StopsItStarting()
    {
        using var squatter = new NamedPipeServerStream(EngineSocket.Name(_home), PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances);

        var e = await Assert.ThrowsAsync<EngineException>(() => StartAsync());

        Assert.That(e.Message, Does.Contain("already listening"));
    }

    private async Task StartAsync(EngineStarter startedBy = EngineStarter.Other)
    {
        _engine = EngineHost.Build(_home, new EngineOptions(startedBy));
        await _engine.StartAsync();
    }

    private async Task<EngineClient> ConnectAsync() =>
        await EngineClient.ConnectAsync(_home, Timeout, CancellationToken.None) ?? throw new AssertionException("The engine isn't running");

    private static bool Fits(string socket)
    {
        try
        {
            _ = new UnixDomainSocketEndPoint(socket);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    // As an engine of another protocol answers hello
    private static async Task RefuseAsync(NamedPipeServerStream pipe, string message)
    {
        await pipe.WaitForConnectionAsync();
        using var reader = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);
        using var hello = JsonDocument.Parse(await reader.ReadLineAsync() ?? throw new AssertionException("The client sent nothing"));
        var id = hello.RootElement.GetProperty("id").GetRawText();
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(
            $$$"""{"jsonrpc":"2.0","id":{{{id}}},"error":{"code":{{{RpcError.ProtocolMismatch}}},"message":"{{{message}}}"}}""" + "\n"));
    }

    // Answers hello, then reads a migrateSecrets call for each place in order, and answers in that order, each with
    // its own store as the file
    private static async Task AnswerInOrderAsync(NamedPipeServerStream pipe, int[] order)
    {
        await pipe.WaitForConnectionAsync();
        using var reader = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);
        await AnswerAsync(pipe, await ReadAsync(reader), new HelloResult(EngineProtocol.Version, AppVersion.Current), ProtocolJson.Default.HelloResult);

        var calls = new List<JsonElement>();
        foreach (var _ in order)
        {
            calls.Add(await ReadAsync(reader));
        }

        foreach (var call in order.Select(i => calls[i]))
        {
            var store = call.GetProperty("params").GetProperty("store").GetString()!;
            await AnswerAsync(pipe, call, new MigrateSecretsResult(0, [], store), ProtocolJson.Default.MigrateSecretsResult);
        }
    }

    private static async Task<JsonElement> ReadAsync(StreamReader reader) =>
        JsonElement.Parse(await reader.ReadLineAsync() ?? throw new AssertionException("The client closed the connection"));

    private static async Task AnswerAsync<T>(NamedPipeServerStream pipe, JsonElement call, T result, JsonTypeInfo<T> type) =>
        await pipe.WriteAsync(EngineProtocol.Line(
            new RpcResponse("2.0", call.GetProperty("id"), JsonSerializer.SerializeToElement(result, type)),
            ProtocolJson.Default.RpcResponse));

    private async Task<Raw> RawAsync()
    {
        var pipe = new NamedPipeClientStream(".", EngineSocket.Name(_home), PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(Timeout, CancellationToken.None);
        return new Raw(pipe);
    }

    // Writes lines as any client could, right or wrong
    private sealed class Raw(NamedPipeClientStream pipe) : IDisposable
    {
        private readonly StreamReader _reader = new(pipe, new UTF8Encoding(false));
        private readonly StreamWriter _writer = new(pipe, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };

        public async Task HelloAsync() =>
            await SendAsync($$$"""{"jsonrpc":"2.0","id":0,"method":"hello","params":{"protocol":{{{EngineProtocol.Version}}},"version":"test"}}""");

        public async Task<JsonElement> SendAsync(string line)
        {
            await _writer.WriteLineAsync(line);
            var response = await ReadLineAsync() ?? throw new AssertionException("The engine closed the connection");
            return JsonElement.Parse(response);
        }

        public async Task<string?> ReadLineAsync()
        {
            using var timeout = new CancellationTokenSource(Timeout);
            return await _reader.ReadLineAsync(timeout.Token);
        }

        // The reader and writer hold nothing of their own, and the writer would throw on a pipe the engine closed
        public void Dispose() => pipe.Dispose();
    }
}
