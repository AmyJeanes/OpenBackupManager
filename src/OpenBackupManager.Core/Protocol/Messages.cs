using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using OpenBackupManager.Core.Configuration;

namespace OpenBackupManager.Core.Protocol;

// JSON-RPC 2.0, one message to a line, so programs in any language can talk to the engine. The client sends hello
// first, and the engine refuses a client whose protocol isn't its own
public static class EngineProtocol
{
    // Goes up when a change would be misread by the other side
    public const int Version = 1;

    public const string Hello = "hello";
    public const string Status = "status";
    public const string Stop = "stop";
    public const string MigrateSecrets = "migrateSecrets";
    public const string CheckSecretStores = "checkSecretStores";
    public const string ReloadConfig = "reloadConfig";
    public const string ListRemotes = "listRemotes";
    public const string RetryRemote = "retryRemote";
    public const string RemoveRemote = "removeRemote";
    public const string ListBackends = "listBackends";
    public const string SetupRemote = "setupRemote";
    public const string ListFolders = "listFolders";
    public const string AnswerSetup = "answerSetup";
    public const string BackSetup = "backSetup";
    public const string CancelSetup = "cancelSetup";

    // LSP's, like StreamJsonRpc's. A notification, so it's never answered, but the call it names is, as cancelled
    public const string CancelRequest = "$/cancelRequest";

#if DEBUG
    // For testing crash reports
    public const string Crash = "crash";
#endif

    public static byte[] Line<T>(T message, JsonTypeInfo<T> type) => [.. JsonSerializer.SerializeToUtf8Bytes(message, type), (byte)'\n'];
}

// Anything may be missing from what a client sends. The engine answers that with an error
public sealed record RpcRequest(
    [property: JsonPropertyName("jsonrpc")] string? JsonRpc = null,
    JsonElement? Id = null,
    string? Method = null,
    JsonElement? Params = null);

public sealed record RpcResponse(
    [property: JsonPropertyName("jsonrpc")] string JsonRpc,
    // Written even when null, as JSON-RPC requires, where ProtocolJson would leave it out
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] JsonElement? Id = null,
    JsonElement? Result = null,
    RpcError? Error = null);

public sealed record RpcError(int Code, string Message)
{
    // JSON-RPC's own codes
    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;

    // Ours, from the range JSON-RPC leaves for servers. The app words some itself, so a code keeps its meaning.
    // `hello` and this reply keep their shape in every version, because they're how two different versions find out
    public const int ProtocolMismatch = -32000;
    public const int HelloFirst = -32001;

    // It couldn't do what was asked, and the message says why
    public const int Failed = -32002;

    // A remote can't be set up without a new config password. That would leave the others' configs unreadable, so
    // the person chooses whether to start afresh, setting them all up again
    public const int NoConfigPassword = -32003;

    // LSP's, with $/cancelRequest
    public const int Cancelled = -32800;
}

public sealed record HelloParams(int Protocol, string Version);

public sealed record HelloResult(int Protocol, string Version);

public sealed record StatusResult(
    string Version,
    int ProcessId,
    DateTimeOffset Started,
    string Config,
    string State,
    EngineStarter StartedBy,
    SecretsStatus Secrets,
    // From the engine's latest read of config.toml. An error leaves the last good settings in use
    IReadOnlyList<ConfigProblem> ConfigProblems,
    // The version an update installed over the engine's own, which runs once the engine is restarted
    string? Installed = null);

// Store is the store in use, as secret-store names it, or null when none is chosen yet. File is the file store's path.
// FromEnvironment names the variables that give secrets instead, such as OBM_RCLONE_CONFIG_SECRET_FILE
public sealed record SecretsStatus(string? Store = null, string? File = null, IReadOnlyList<string>? FromEnvironment = null);

public sealed record MigrateSecretsParams(string Store);

// From is the store they were in, as secret-store names it, or null when none was chosen. When it's the store asked
// for, nothing was moved. Left names the secrets that couldn't be removed from it. File is the file store's path
public sealed record MigrateSecretsResult(int Moved, IReadOnlyList<string> Left, string File, string? From = null);

// Each store this OS has, as secret-store names it, and whether the engine can use it now, by listing what it holds,
// which never asks to unlock it. Reason says why one can't, such as that nothing provides Secret Service
public sealed record CheckSecretStoresResult(IReadOnlyList<SecretStoreCheck> Stores);

public sealed record SecretStoreCheck(string Store, SecretStoreState State, string? Reason = null);

public enum SecretStoreState
{
    Usable,

    // Not on this device, or not answering, so nothing can be kept there
    Unavailable,

    // There, but it can't be used until it's unlocked
    Locked,
}

// Each remote in config.toml, in its order there
public sealed record ListRemotesResult(IReadOnlyList<RemoteInfo> Remotes);

// Root is the path inside the remote, as config.toml has it, or empty for the whole remote. Type is rclone's, such as
// drive, once its rclone has started since the engine did, and kept while it tries again
public sealed record RemoteInfo(string Id, string Name, string Root, RemoteStatus Status, string? Type = null);

// Starts a remote again that's stopped trying, or tries now one that's waiting to
public sealed record RetryRemoteParams(string Id);

// Once it's started, or still starting after 30 s. WasRunning when it already was, so nothing was done
public sealed record RetryRemoteResult(RemoteStatus Remote, bool WasRunning = false);

// Takes it out of config.toml, and deletes its rclone config and cache. Refused while it's being set up again
public sealed record RemoveRemoteParams(string Id);

// Once its rclone has quit and its files are deleted. ConfigNotDeleted is why its config couldn't be, if it couldn't,
// which the engine tries again when it next starts
public sealed record RemoveRemoteResult(string? ConfigNotDeleted = null);

// The backends a remote can be set up with: the Optimised ones first, then the rest by rclone's tier and name
public sealed record ListBackendsResult(IReadOnlyList<BackendInfo> Backends);

// Type is what setupRemote takes. Title is what it's listed as, when that isn't its name, such as local's, whose name
// would be a type too narrow for a NAS. Description says more, for an Optimised one only. Tier is rclone's rating, from
// 1 (Core) to 4 (Experimental). CanSync and CanVersion are rclone's word for the type, which a remote can differ from
// (see docs/design/rclone-bundling.md)
public sealed record BackendInfo(
    string Type,
    string Name,
    bool Optimised,
    int Tier,
    Uri Docs,
    bool CanSync = true,
    bool CanVersion = true,
    string? Description = null,
    string? Title = null);

// Sets a remote up through rclone's own questions, or one that needs setting up again. Without an id, the engine makes
// one from the type, such as onedrive or onedrive-2. Parameters answer any question by its name, over the engine's
// preset for the backend, such as someone's own client ID. A new one is asked for its name first, unless it's given,
// and for its root last. It's added to config.toml once it's set up. Advanced asks rclone's advanced options too, and
// what the preset would answer, with its answers as the defaults
public sealed record SetupRemoteParams(
    string Type,
    string? Id = null,
    string? Name = null,
    IReadOnlyDictionary<string, string>? Parameters = null,
    bool StartAfresh = false,
    bool Advanced = false);

// The id it's set up as, which the calls after it take. Remote as in SetupStep
public sealed record SetupRemoteResult(string Id, SetupQuestion? Question = null, RemoteStatus? Remote = null);

public sealed record AnswerSetupParams(string Id, string Answer);

// Asks the question before again, as SetupStep, with what was answered as Previous. Once it's answered, it goes on as
// if the answers after it were never given. While a sign-in waits, the client cancels its
// answer to SignIn with cancelRequest first, which leaves it waiting, and going back stops it. Back over a sign-in
// that's finished means signing in again. Back at SignInDone, which a cancelled SignIn can have got to, gives it again
public sealed record BackSetupParams(string Id);

// The next question, or none once it's set up, when Remote is the remote as config.toml now has it, with its name
public sealed record SetupStep(SetupQuestion? Question = null, RemoteStatus? Remote = null);

// One of rclone's questions, in its own words, which are only in English. The first paragraph of Help is the question,
// its lines joined because rclone wraps them, and any after it help answer it. Choices are the answers it suggests,
// always with the default among them when there are any, and Exclusive says it has to be one of them. Error is what
// rclone said about the step before, if anything. Previous is what was answered before going back over it, for the
// client to start from, such as typed in already, while an empty answer still gives Default. Never a password's.
// CanGoBack says whether backSetup can, which it can't for the first question or SignInDone
public sealed record SetupQuestion(
    string Name,
    string Help,
    string Default,
    IReadOnlyList<SetupChoice> Choices,
    bool Required,
    bool IsPassword,
    bool Exclusive,
    string Type,
    string? Error = null,
    RootFolder? Folder = null,
    Uri? Link = null,
    string? Previous = null,
    bool CanGoBack = false)
{
    // Ours, which clients word themselves. No rclone question's name starts with obm-. The name is asked first, and
    // the default is the backend's name, numbered when it's taken, such as OneDrive 2. An empty answer takes it
    public const string RemoteName = "obm-name";

    // After rclone's. The root is the path inside the remote, as rclone takes it, such as Backups/, or empty
    // for the whole remote. listFolders helps choose it
    public const string Root = "obm-root";

    // Whether to use the root chosen, yes or no, with what's there in Folder. No asks for the root again
    public const string RootConfirm = "obm-root-confirm";

    // rclone's waiting for someone to sign in in a browser, at Link, which the client opens. Answered with anything
    // once it has, and the answer comes back once they've signed in
    public const string SignIn = "obm-sign-in";

    // After SignIn, once the browser's part is over and rclone carries on, such as listing a OneDrive's drives, so the
    // client can say so while it waits. Not that it worked: answered with anything, it comes back with rclone's next
    // question once it has, or its error, such as when access was refused in the browser
    public const string SignInDone = "obm-sign-in-done";
}

// Path is the root in the remote's own case. NearMiss is a folder that's there, for one that isn't, that it may have
// been meant to be. AboveUnlisted is when a folder above couldn't be listed, so a backup there (which would be
// refused), or the case of its name, couldn't be checked
public sealed record RootFolder(string Path, RootFolderState State, int Folders, int Files, string? NearMiss = null, bool AboveUnlisted = false);

public enum RootFolderState
{
    // Made if it's used
    Missing,
    Empty,

    // None of them Open Backup Manager's, which are left alone beside its own
    HasFiles,
}

public sealed record SetupChoice(string Value, string Help);

// The folders at a path on a remote being set up, once it's signed in. The path comes back in the remote's own case
public sealed record ListFoldersParams(string Id, string Path);

// Path ends in Separator unless it's the top. Files is how many are in Path itself. Labels are drives' names, by
// folder. IgnoresCase says whether the remote takes work for Work
public sealed record ListFoldersResult(
    string Path,
    IReadOnlyList<string> Folders,
    int Files = 0,
    string Separator = "/",
    FolderLevel Level = FolderLevel.Folder,
    bool IgnoresCase = false,
    IReadOnlyDictionary<string, string>? Labels = null);

public enum FolderLevel
{
    Folder,

    // local's top on Windows, which holds no files and can't have folders made in it
    Drives,

    // A bucket remote's top, such as S3's, which holds no files, where a new folder is a new bucket
    Buckets,
}

// Leaves a remote that needs setting up again as it was
public sealed record CancelSetupParams(string Id);

public sealed record CancelSetupResult;

// Stops a call this client is waiting on, by its id, whether it's being answered or waiting its turn
public sealed record CancelRequestParams(JsonElement Id);

// What reading config.toml again found, as status gives it
public sealed record ReloadConfigResult(IReadOnlyList<ConfigProblem> Problems);

// Quit in the tray app stops only an engine the app started
[JsonConverter(typeof(JsonStringEnumConverter<EngineStarter>))]
public enum EngineStarter
{
    // By hand, or by something the user set up themselves, such as Task Scheduler
    [JsonStringEnumMemberName("other")]
    Other,

    [JsonStringEnumMemberName("app")]
    App,

    // By the OS's service manager, from obm service install
    [JsonStringEnumMemberName("service")]
    Service,
}

// The engine replies, then stops, closing every connection. The reason finishes "Stopping because" in its log, such
// as "the app is quitting"
public sealed record StopParams(string Reason);

public sealed record StopResult;

#if DEBUG
// The engine replies, then crashes as it's asked
public sealed record CrashParams(string How)
{
    public const string OnAnotherThread = "on-another-thread";

    // Skips .NET's handlers, the same as a crash inside Windows' own code would
    public const string FailFast = "fail-fast";
}

public sealed record CrashResult;
#endif

// Nullable annotations are kept to, so a message missing what it needs isn't read. Nulls are left out, so each nullable
// parameter defaults to null, or a message holding one couldn't be read
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true,
    Converters =
    [
        typeof(CamelCaseEnumConverter<ConfigProblemKind>),
        typeof(CamelCaseEnumConverter<RemoteState>),
        typeof(CamelCaseEnumConverter<RemoteReason>),
        typeof(CamelCaseEnumConverter<RootFolderState>),
        typeof(CamelCaseEnumConverter<FolderLevel>),
        typeof(CamelCaseEnumConverter<SecretStoreState>),
    ])]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(RpcRequest))]
[JsonSerializable(typeof(RpcResponse))]
[JsonSerializable(typeof(HelloParams))]
[JsonSerializable(typeof(HelloResult))]
[JsonSerializable(typeof(StatusResult))]
[JsonSerializable(typeof(SecretsStatus))]
[JsonSerializable(typeof(StopParams))]
[JsonSerializable(typeof(StopResult))]
[JsonSerializable(typeof(MigrateSecretsParams))]
[JsonSerializable(typeof(MigrateSecretsResult))]
[JsonSerializable(typeof(CheckSecretStoresResult))]
[JsonSerializable(typeof(ReloadConfigResult))]
[JsonSerializable(typeof(ListRemotesResult))]
[JsonSerializable(typeof(RetryRemoteParams))]
[JsonSerializable(typeof(RetryRemoteResult))]
[JsonSerializable(typeof(RemoveRemoteParams))]
[JsonSerializable(typeof(RemoveRemoteResult))]
[JsonSerializable(typeof(ListBackendsResult))]
[JsonSerializable(typeof(SetupRemoteParams))]
[JsonSerializable(typeof(SetupRemoteResult))]
[JsonSerializable(typeof(ListFoldersParams))]
[JsonSerializable(typeof(ListFoldersResult))]
[JsonSerializable(typeof(AnswerSetupParams))]
[JsonSerializable(typeof(BackSetupParams))]
[JsonSerializable(typeof(SetupStep))]
[JsonSerializable(typeof(CancelSetupParams))]
[JsonSerializable(typeof(CancelSetupResult))]
[JsonSerializable(typeof(CancelRequestParams))]
#if DEBUG
[JsonSerializable(typeof(CrashParams))]
[JsonSerializable(typeof(CrashResult))]
#endif
public sealed partial class ProtocolJson : JsonSerializerContext;

// By name, because a number would change meaning when a value's added before it
public sealed class CamelCaseEnumConverter<T>() : JsonStringEnumConverter<T>(JsonNamingPolicy.CamelCase)
    where T : struct, Enum;
