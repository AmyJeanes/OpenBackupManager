namespace OpenBackupManager.Core.Platform;

// A store that can't be used just now. Reason is only why, such as that the keyring is locked, for saying alongside
// the store's name, as the message says what couldn't be done too
public abstract class SecretStoreException(string message, string reason, Exception? innerException = null) : InvalidOperationException(message, innerException)
{
    public string Reason { get; } = reason;
}

// A store that isn't on this computer, such as Secret Service with no D-Bus session or nothing providing it, or with no
// default keyring (the only one it saves in). Nothing saved from here can be in it
public sealed class SecretStoreUnavailableException(string message, string reason, Exception? innerException = null)
    : SecretStoreException(message, reason, innerException);

// A store that's there but locked, so what's in it can't be listed or removed until it's unlocked
public sealed class SecretStoreLockedException(string message, string reason) : SecretStoreException(message, reason)
{
    public SecretStoreLockedException(string message)
        : this(message, message)
    {
    }
}

// A store that's there but failed, such as one that didn't answer in time
public sealed class SecretStoreFailedException(string message, string reason, Exception? innerException = null)
    : SecretStoreException(message, reason, innerException);
