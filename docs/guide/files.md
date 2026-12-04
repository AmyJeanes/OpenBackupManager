# Files and folders

Where Open Backup Manager keeps its files, and what's in them.

## Your data

Everything Open Backup Manager keeps about this device, such as its logs, is its data.

=== "Windows"

    It all goes in one folder, the data folder, `%LocalAppData%\OpenBackupManager\`.

    | | Folder |
    | --- | --- |
    | Settings | `%LocalAppData%\OpenBackupManager\` |
    | Logs | `%LocalAppData%\OpenBackupManager\logs\` |
    | Crash reports | `%LocalAppData%\OpenBackupManager\crashes\` |

    The settings are `config.toml`, and `config.toml.bak`, the version before the app last changed it. See [Settings](settings.md). The app also keeps `last-version` there: the version that last ran, so it can say when it's been updated. `app.lock` and `engine.lock` make sure only one app and one engine run. Leave them alone.

=== "macOS"

    Each kind of file goes in the usual folder for it.

    | | Folder |
    | --- | --- |
    | Settings | `~/.config/openbackupmanager/` |
    | Logs | `~/Library/Logs/OpenBackupManager/` |
    | Crash reports | `~/Library/Application Support/OpenBackupManager/crashes/` |

    The engine also keeps `engine.lock` and `run/engine.sock` in its own folder, `~/Library/Application Support/OpenBackupManager/`. They make sure only one engine runs and let `obm` talk to it. Leave them alone.

    The settings folder and the engine's own folder are made so only you can open them, and so are `config.toml` and `engine.lock`. That way, another user on the Mac can't keep the engine from starting.

    `XDG_CONFIG_HOME` moves the settings folder, the same as for command line tools such as `gh`.

=== "Linux"

    Each kind of file goes in the usual folder for it.

    | | Folder |
    | --- | --- |
    | Settings | `~/.config/openbackupmanager/` |
    | Logs | `~/.local/state/openbackupmanager/logs/` |
    | Crash reports | `~/.local/state/openbackupmanager/crashes/` |

    The engine also keeps `engine.lock` and `run/engine.sock` in its own folder, `~/.local/state/openbackupmanager/`. They make sure only one engine runs and let `obm` talk to it. Leave them alone.

    The settings folder and the engine's own folder are made so only you can open them, like other apps' folders, and so are `config.toml` and `engine.lock`. That way, another user on the computer can't keep the engine from starting.

    `XDG_CONFIG_HOME` and `XDG_STATE_HOME` move these folders as they do for other apps.

With [`secret-store`](settings.md#secret-store) set to `file`, the engine keeps your secrets in `secrets.json`, in the data folder on Windows and the engine's own folder on macOS and Linux. It's protected only by its permissions, so anyone who can read it, including an administrator, can connect to your remotes. A backup or synced copy of the folder has your secrets in plain text. Keep it out of anything you share or sync.

Each remote, somewhere your backups go, has an rclone config of its own beside `secrets.json`, such as `rclone/onedrive.conf`, with its connection details: what it needs to connect, such as a sign-in, a password or access keys. It's encrypted with a password kept with your secrets. rclone, which the engine uses to reach your remotes, writes a log for each, such as `rclone-onedrive.log`, with the other logs, and keeps its cache in `%LocalAppData%\OpenBackupManager\cache\` on Windows, `~/Library/Caches/OpenBackupManager/` on macOS and `~/.cache/openbackupmanager/` on Linux.

Removing a remote, with `obm remote remove` or by taking it out of `config.toml`, deletes its rclone config and cache, but keeps its log. Deleting `config.toml` removes every remote.

If `--home <folder>` was given, or the `OBM_HOME` environment variable is set, everything goes in that folder instead.

### When the password for your remotes is gone {#lost-config-password}

If the password that protects your remotes' connection details isn't with your secrets any more, such as after [`secret-store`](settings.md#secret-store) was changed by hand or the store was reset, each remote needs setting up, and setting one up asks whether to reset your remotes' connection details. Either:

- Bring the password back, and your remotes carry on as they were: change `secret-store` back, restore `secrets.json` from a backup, or, if you know the password, give it in `OBM_RCLONE_CONFIG_SECRET` or a file named in `OBM_RCLONE_CONFIG_SECRET_FILE`, as [Docker](docker.md#moving-the-password) does. Then run `obm remote retry` for each remote, or restart the engine. A changed environment variable needs a restart.
- Or reset them: every remote's connection details are deleted, and each is set up again with `obm remote add --id <id>`, signing in again. Your backups stay on the remotes as they are.

## Logs

Open Backup Manager writes what it does to logs. If something goes wrong, they're the first place to look, and they're worth attaching to a bug report, as [Sharing diagnostics](#sharing-diagnostics) describes.

=== "Windows"

    The app and the engine each have their own. The app's, such as `app-20261014.log`, has it starting up, checking for and installing updates, and any problems with the settings file. The engine's, such as `engine-20261014.log`, has what `obmd` does.

=== "macOS"

    The engine, `obmd`, writes one, such as `engine-20261014.log`.

=== "Linux"

    The engine, `obmd`, writes one, such as `engine-20261014.log`.

- There's a file for each day. A day that writes more than 10 MB carries on in a file such as `engine-20261014_001.log`, and so on.
- Only the newest 7 files of each are kept, usually about a week.
- `obm` doesn't keep a log: what it has to say, it prints in the terminal.
- Passwords and tokens are never written to the logs, so they're safe to share.

## Crash reports

If the engine closes unexpectedly, it writes a report to the crash reports folder: what went wrong, its version, the OS version and the end of its log. Only the newest 10 are kept. `obm status` lists those you haven't seen yet, `obm crashes list` lists them all, `obm crashes show` shows one and counts it as seen, and `obm crashes report` opens a new GitHub issue with one filled in, as [Command line](command-line.md#commands) describes.

=== "Windows"

    The app writes one too when it closes unexpectedly. Some crashes stop either of them before they can write anything. The next time it starts, it looks for what Windows recorded about them in Event Viewer and writes the report then. The app shows each report once, with Report on GitHub to open a new GitHub issue with it filled in: its own the next time it starts, and the engine's once it has started the engine again. The app and `obm` share what you've seen, so a report seen in one isn't new in the other.

    Windows also starts the app again after a crash, as long as it had been running for at least a minute, and the app starts the engine again whenever it stops.

=== "macOS"

    Some crashes stop the engine before it can write anything. Then the next time it starts, it writes the report, with what macOS recorded about the crash and, if you used `obm service install`, what the engine printed as it closed. It doesn't if your Mac has restarted since, because the power going or a restart isn't a crash. If you used `obm service install`, launchd starts the engine again.

=== "Linux"

    Some crashes stop the engine before it can write anything. Then the next time it starts, it writes the report, with what the engine printed as it closed if you used `obm service install`. It doesn't if your computer has restarted since, because the power going or a restart isn't a crash. If you used `obm service install`, systemd starts the engine again.

## Sharing diagnostics

`obm diagnostics export` saves what helps find out what went wrong in one zip, as [Command line](command-line.md#commands) describes: the logs, the crash reports, `config.toml`, a summary, and what the OS kept from the last 7 days.

=== "Windows"

    What Windows recorded in Event Viewer about the app, `obmd` or `obm` crashing or not responding, in `windows-events.txt`. Only your account's copies are included, and it says how many other entries were left out.

    The log of installing the app's updates, in `logs`. It says why an update didn't install.

=== "macOS"

    The crash reports macOS wrote for `obmd` or `obm`, in `diagnostic-reports`.

=== "Linux"

    What systemd's journal has from the engine, if you used `obm service install`, in `journal.txt`.

Your secrets are never included. Sensitive details have been redacted where possible, but logs can still name your folders and files. Look inside before you share it.

Attach the zip to your issue. If it has things you'd rather not post publicly, email it to the address on [AmyJeanes's GitHub profile](https://github.com/AmyJeanes) instead, and say in the issue that you've sent it.

## The app itself

=== "Windows"

    The app is installed in `%LocalAppData%\OpenBackupManager.App\`, along with any update it has downloaded. Updates replace what's there. Don't keep anything of your own in it.

=== "macOS"

    There's no app for macOS yet.

=== "Linux"

    There's no app for Linux yet.

## Uninstalling

=== "Windows"

    Uninstalling removes the app, its Start menu shortcut, its notifications and its start at login, but leaves your data and secrets, so installing it again picks up where you left off. To remove them too, quit the app and run `obm data remove` before you uninstall it.

=== "macOS"

    To remove `obm` and `obmd`, run `obm service uninstall` if you used it, then delete the folder you unpacked them into, such as `~/.local/share/openbackupmanager`, and their links, such as `~/.local/bin/obm` and `~/.local/bin/obmd`. Your data and secrets stay, so installing them again picks up where you left off. To remove those too, run `obm data remove` first.

=== "Linux"

    If you installed the `.deb` or `.rpm`, remove it with `sudo apt remove openbackupmanager` or `sudo dnf remove openbackupmanager`. The engine notices, removes its service if you used `obm service install`, and stops. Otherwise, run `obm service uninstall` if you used it, then delete the folder you unpacked them into, such as `~/.local/share/openbackupmanager`, and their links, such as `~/.local/bin/obm` and `~/.local/bin/obmd`. In Docker, remove the container.

    Your data and secrets stay, so installing again picks up where you left off. To remove those too, run `obm data remove` first. In Docker, they're in the folder or volume you gave it as `/config`. Run `docker compose down`, then delete that folder, such as with `rm -rf config`, using `sudo` if another user owns it. For a named volume, `docker compose down -v` removes it.

`obm data remove` stops the engine and removes its service, then removes everything above and your secrets, from wherever they're kept. In a home folder, it removes only its own files, and leaves anything else there. It lists what it removes and asks first. If a store that may have your secrets is locked or can't be reached, such as the keyring over SSH, it says so, leaves the rest of your data, and exits with 1, so you can unlock it and run it again.
