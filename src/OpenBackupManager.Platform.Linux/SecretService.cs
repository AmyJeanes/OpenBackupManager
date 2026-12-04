using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using OpenBackupManager.Core;
using OpenBackupManager.Core.Platform;
using Tmds.DBus.Protocol;

namespace OpenBackupManager.Platform.Linux;

// Over D-Bus itself, like go-keyring, so no native library has to be installed. Only tests pass a bus address
[SupportedOSPlatform("linux")]
public sealed class SecretService(string prefix, string? bus = null) : ISecretStore
{
    // An unlocked keyring answers in a fraction of a second, so one that doesn't answer in this time isn't going to
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    // From the default keyring or any other, such as one that was the default when it was saved, the same as listing
    public Task<Secret?> ReadAsync(string name, CancellationToken cancellationToken = default) => UseAsync<Secret?>("read", name, async keyring =>
    {
        if (await keyring.SearchAsync(Attributes(name)) is not [var item, ..])
        {
            var (unlocked, locked) = await keyring.SearchEveryKeyringAsync(Attributes(name));
            if (unlocked is not [var elsewhere, ..])
            {
                if (locked.Length > 0)
                {
                    throw Locked("read", name, "a keyring holding it is locked");
                }

                return null;
            }

            item = elsewhere;
        }

        return new Secret(Encoding.UTF8.GetString(await keyring.GetSecretAsync(item)));
    }, cancellationToken);

    public Task SaveAsync(string name, Secret secret, CancellationToken cancellationToken = default) => UseAsync("save", name, async keyring =>
    {
        // SearchItems matches whole values only, so the prefix has its own attribute for listing
        var saved = await keyring.CreateItemAsync(Service(name), new(Attributes(name)) { ["home"] = prefix }, Encoding.UTF8.GetBytes(secret.Reveal()));

        // So it's the only copy: saving replaces one with the same attributes only if the keyring follows the spec,
        // and only in the default keyring
        var (unlocked, _) = await keyring.SearchEveryKeyringAsync(Attributes(name));
        foreach (var item in unlocked)
        {
            if (item != saved)
            {
                await keyring.DeleteAsync(item);
            }
        }

        return true;
    }, cancellationToken);

    // From every keyring, not only the default one, so a copy left in one that used to be the default goes too
    public Task<bool> RemoveAsync(string name, CancellationToken cancellationToken = default) => UseAsync("remove", name, async keyring =>
    {
        var (unlocked, locked) = await keyring.SearchEveryKeyringAsync(Attributes(name));
        if (locked.Length > 0)
        {
            throw Failed("remove", name, "a keyring holding it is locked");
        }

        foreach (var item in unlocked)
        {
            await keyring.DeleteAsync(item);
        }

        return unlocked.Length > 0;
    }, cancellationToken);

    public Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default) => ConnectAsync("list", "the saved secrets", async keyring =>
    {
        var (unlocked, locked) = await keyring.SearchEveryKeyringAsync(new() { ["home"] = prefix });
        if (locked.Length > 0)
        {
            throw Locked("list", "the saved secrets", "a keyring holding them is locked");
        }

        var names = new List<string>();
        foreach (var item in unlocked)
        {
            var attributes = await keyring.AttributesAsync(item);
            if (attributes.GetValueOrDefault("account") is { } name && SecretName.IsValid(name) && attributes.GetValueOrDefault("service") == Service(name))
            {
                names.Add(name);
            }
        }

        return (IReadOnlyList<string>)[.. names.Distinct().Order(StringComparer.Ordinal)];
    }, cancellationToken);

    private string Service(string name) => $"{prefix}/{name}";

    private Dictionary<string, string> Attributes(string name) => new() { ["service"] = Service(name), ["account"] = name };

    private async Task<T> UseAsync<T>(string action, string name, Func<Keyring, Task<T>> use, CancellationToken cancellationToken)
    {
        SecretName.Check(name);
        return await ConnectAsync(action, name, use, cancellationToken);
    }

    // what is the secret's name, or the saved secrets when listing them all
    private async Task<T> ConnectAsync<T>(string action, string what, Func<Keyring, Task<T>> use, CancellationToken cancellationToken)
    {
        var address = (bus ?? SessionBus(Environment.GetEnvironmentVariable, NativeMethods.getuid())) ?? throw Unavailable(action, what, "there's no D-Bus session to reach it through, because `DBUS_SESSION_BUS_ADDRESS` isn't set and `XDG_RUNTIME_DIR` has no bus");

        try
        {
            using var connection = new DBusConnection(address);
            await connection.ConnectAsync().AsTask().WaitAsync(Timeout, cancellationToken);
            var keyring = await Keyring.DefaultAsync(connection, reason => Failed(action, what, reason), cancellationToken)
                ?? throw Unavailable(action, what, "it has no default keyring, which is where secrets are saved. Set one in your keyring app, such as Passwords and Keys or KWallet Manager");

            // secret-tool reports one in a locked keyring as missing, so this checks first, and never asks to unlock it
            if (await keyring.LockedAsync())
            {
                throw Locked(action, what, "the keyring is locked");
            }

            return await use(keyring);
        }
        catch (DBusErrorReplyException e) when (e.ErrorName == "org.freedesktop.DBus.Error.ServiceUnknown")
        {
            throw Unavailable(action, what, "nothing provides it, such as GNOME Keyring or KWallet", e);
        }
        catch (DBusConnectFailedException e)
        {
            throw Unavailable(action, what, $"D-Bus at {address} can't be reached: {e.Message}", e);
        }
        catch (TimeoutException)
        {
            throw Failed(action, what, $"it didn't answer within {Timeout.TotalSeconds} seconds");
        }
        catch (Exception e) when (e is DBusExceptionBase or CryptographicException)
        {
            throw Failed(action, what, e.Message);
        }
    }

    // The session bus's address. Without the variable, such as over some SSH setups, with su or from cron, it's the
    // bus in XDG_RUNTIME_DIR (/run/user/<uid> under systemd), where sd-bus and GLib look for it. Null if there's none
    internal static string? SessionBus(Func<string, string?> environment, uint userId)
    {
        if (environment("DBUS_SESSION_BUS_ADDRESS") is { Length: > 0 } address)
        {
            return address;
        }

        var folder = environment("XDG_RUNTIME_DIR") is { Length: > 0 } runtime ? runtime : "/run/user/" + userId.ToString(CultureInfo.InvariantCulture);
        var socket = Path.Combine(folder, "bus");
        return File.Exists(socket) ? "unix:path=" + Escape(socket) : null;
    }

    // D-Bus addresses take only these bytes as they are, and the rest as %xx
    private static string Escape(string value)
    {
        var escaped = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            if (char.IsAsciiLetterOrDigit((char)b) || "-_/.\\*".Contains((char)b, StringComparison.Ordinal))
            {
                escaped.Append((char)b);
            }
            else
            {
                escaped.Append('%').Append(b.ToString("x2", CultureInfo.InvariantCulture));
            }
        }

        return escaped.ToString();
    }

    private static SecretStoreFailedException Failed(string action, string name, string reason) =>
        new($"Secret Service couldn't {action} {name}: {reason}", reason);

    private static SecretStoreUnavailableException Unavailable(string action, string name, string reason, Exception? innerException = null) =>
        new($"Secret Service couldn't {action} {name}: {reason}", reason, innerException);

    private static SecretStoreLockedException Locked(string action, string name, string reason) =>
        new($"Secret Service couldn't {action} {name}: {reason}", reason);

    // The default collection (the one secret-tool uses), through the calls the Secret Service API spec describes
    private sealed class Keyring(DBusConnection connection, string collection, Func<string, Exception> failed, CancellationToken cancellationToken)
    {
        private const string Destination = "org.freedesktop.secrets";
        private const string ServicePath = "/org/freedesktop/secrets";
        private const string ServiceInterface = "org.freedesktop.Secret.Service";
        private const string CollectionInterface = "org.freedesktop.Secret.Collection";
        private const string ItemInterface = "org.freedesktop.Secret.Item";

        // The spec's path for no collection, or no prompt
        private const string None = "/";

        private Session? _session;

        // Null if there's none
        public static async Task<Keyring?> DefaultAsync(DBusConnection connection, Func<string, Exception> failed, CancellationToken cancellationToken)
        {
            var collection = await CallAsync(connection, ServicePath, ServiceInterface, "ReadAlias", "s", (ref writer) => writer.WriteString("default"),
                (message, _) => message.GetBodyReader().ReadObjectPathAsString(), cancellationToken);
            return collection == None ? null : new Keyring(connection, collection, failed, cancellationToken);
        }

        public Task<bool> LockedAsync() => CallAsync(collection, "org.freedesktop.DBus.Properties", "Get", "ss",
            (ref writer) =>
            {
                writer.WriteString(CollectionInterface);
                writer.WriteString("Locked");
            },
            (message, _) =>
            {
                var reader = message.GetBodyReader();
                reader.ReadSignature("b");
                return reader.ReadBool();
            });

        public Task<Dictionary<string, string>> AttributesAsync(string item) => CallAsync(item, "org.freedesktop.DBus.Properties", "Get", "ss",
            (ref writer) =>
            {
                writer.WriteString(ItemInterface);
                writer.WriteString("Attributes");
            },
            (message, _) =>
            {
                var reader = message.GetBodyReader();
                reader.ReadSignature("a{ss}");
                var attributes = new Dictionary<string, string>();
                var end = reader.ReadDictionaryStart();
                while (reader.HasNext(end))
                {
                    var key = reader.ReadString();
                    attributes[key] = reader.ReadString();
                }

                return attributes;
            });

        public Task<string[]> SearchAsync(Dictionary<string, string> attributes) =>
            CallAsync(collection, CollectionInterface, "SearchItems", "a{ss}", (ref writer) => WriteAttributes(ref writer, attributes),
                (message, _) =>
                {
                    var reader = message.GetBodyReader();
                    return ReadPaths(ref reader);
                });

        public Task<(string[] Unlocked, string[] Locked)> SearchEveryKeyringAsync(Dictionary<string, string> attributes) =>
            CallAsync(ServicePath, ServiceInterface, "SearchItems", "a{ss}", (ref writer) => WriteAttributes(ref writer, attributes),
                (message, _) =>
                {
                    var reader = message.GetBodyReader();
                    return (ReadPaths(ref reader), ReadPaths(ref reader));
                });

        public async Task<byte[]> GetSecretAsync(string item)
        {
            var session = await GetSessionAsync();
            var (sessionPath, parameters, value) = await CallAsync(item, ItemInterface, "GetSecret", "o", (ref writer) => writer.WriteObjectPath(session.Path),
                (message, _) =>
                {
                    var reader = message.GetBodyReader();
                    reader.AlignStruct();
                    return (reader.ReadObjectPathAsString(), reader.ReadArrayOfByte(), reader.ReadArrayOfByte());
                });

            // Checked before decrypting, which would otherwise fail with a less clear message
            if (sessionPath != session.Path || !Session.IsEncrypted(parameters, value))
            {
                throw failed("it sent back a secret that isn't encrypted for this session");
            }

            return session.Decrypt(parameters, value);
        }

        public async Task<string> CreateItemAsync(string label, Dictionary<string, string> attributes, byte[] secret)
        {
            var session = await GetSessionAsync();
            var (parameters, value) = session.Encrypt(secret);
            var (item, prompt) = await CallAsync(collection, CollectionInterface, "CreateItem", "a{sv}(oayays)b",
                (ref writer) =>
                {
                    var properties = writer.WriteDictionaryStart();
                    writer.WriteDictionaryEntryStart();
                    writer.WriteString("org.freedesktop.Secret.Item.Label");
                    writer.WriteVariantString(label);
                    writer.WriteDictionaryEntryStart();
                    writer.WriteString("org.freedesktop.Secret.Item.Attributes");
                    writer.WriteVariant(new Dict<string, string>(attributes));
                    writer.WriteDictionaryEnd(properties);

                    writer.WriteStructureStart();
                    writer.WriteObjectPath(session.Path);
                    writer.WriteArray(parameters);
                    writer.WriteArray(value);
                    writer.WriteString("text/plain");

                    // Replaces an item with the same attributes
                    writer.WriteBool(true);
                },
                (message, _) =>
                {
                    var reader = message.GetBodyReader();
                    return (reader.ReadObjectPathAsString(), reader.ReadObjectPathAsString());
                });
            NoPromptNeeded(prompt);
            return item;
        }

        public async Task DeleteAsync(string item) =>
            NoPromptNeeded(await CallAsync(item, ItemInterface, "Delete", null, null, (message, _) => message.GetBodyReader().ReadObjectPathAsString()));

        // The keyring is unlocked, so it shouldn't ask. The engine has nowhere to show a prompt
        private void NoPromptNeeded(string prompt)
        {
            if (prompt != None)
            {
                throw failed("it asked to show a prompt");
            }
        }

        private async Task<Session> GetSessionAsync() => _session ??= await Session.OpenAsync(OpenSessionAsync);

        private Task<(byte[] Output, string Path)> OpenSessionAsync(string algorithm, byte[] input) =>
            CallAsync(ServicePath, ServiceInterface, "OpenSession", "sv",
                (ref writer) =>
                {
                    writer.WriteString(algorithm);
                    writer.WriteVariant(VariantValue.Array(input));
                },
                (message, _) =>
                {
                    var reader = message.GetBodyReader();
                    reader.ReadSignature("ay");
                    return (reader.ReadArrayOfByte(), reader.ReadObjectPathAsString());
                });

        private static string[] ReadPaths(ref Reader reader) => [.. reader.ReadArrayOfObjectPath().Select(path => path.ToString())];

        private static void WriteAttributes(ref MessageWriter writer, Dictionary<string, string> attributes)
        {
            var start = writer.WriteDictionaryStart();
            foreach (var (key, value) in attributes)
            {
                writer.WriteDictionaryEntryStart();
                writer.WriteString(key);
                writer.WriteString(value);
            }

            writer.WriteDictionaryEnd(start);
        }

        private delegate void Body(ref MessageWriter writer);

        private Task<T> CallAsync<T>(string path, string @interface, string member, string? signature, Body? body, MessageValueReader<T> reader) =>
            CallAsync(connection, path, @interface, member, signature, body, reader, cancellationToken);

        // The message is written before anything is awaited, because its writer can't be kept across an await
        private static Task<T> CallAsync<T>(DBusConnection connection, string path, string @interface, string member, string? signature, Body? body,
            MessageValueReader<T> reader, CancellationToken cancellationToken)
        {
            var writer = connection.GetMessageWriter();
            MessageBuffer message;
            try
            {
                writer.WriteMethodCallHeader(destination: Destination, path: path, @interface: @interface, member: member, signature: signature);
                body?.Invoke(ref writer);
                message = writer.CreateMessage();
            }
            finally
            {
                writer.Dispose();
            }

            return connection.CallMethodAsync(message, reader).WaitAsync(Timeout, cancellationToken);
        }
    }

    private static class NativeMethods
    {
        [DllImport("libc")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        public static extern uint getuid();
    }
}
