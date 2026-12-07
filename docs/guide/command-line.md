# Command line

`obm` is Open Backup Manager's command line. `obmd` is its engine, which does the work in the background. Both run on Windows, macOS and Linux.

=== "Windows"

    The app installs both and puts `obm` on your PATH. After installing, open a new terminal to use it.

=== "macOS"

    Download both and put them on your PATH, as [Getting started](getting-started.md#install-it) describes.

=== "Linux"

    Download both and put them on your PATH, as [Getting started](getting-started.md#install-it) describes.

## Commands

| Command | What it does |
| --- | --- |
| `obm --version` | Shows the version. |
| `obm status` | Shows how the engine and each remote are doing, any errors in `config.toml`, and any [crash reports](files.md#crash-reports) you haven't seen. |
| `obm remote add` | Sets up somewhere new for backups to go, such as your OneDrive. |
| `obm remote list` | Lists the remotes, with each one's type, folder and state. |
| `obm remote remove [<id>]` | Removes a remote from this device, with its connection details. Any backups on it aren't deleted. It asks which remote unless you give its id, then asks first. |
| `obm remote retry [<id>]` | Tries a remote again now, such as once its password is back in the secret store. It asks which remote unless you give its id. |
| `obm service install` | macOS and Linux: starts the engine now and whenever you sign in, and again if it fails. See [The engine](#the-engine). |
| `obm service uninstall` | macOS and Linux: stops the engine, and stops it starting when you sign in. |
| `obm secrets migrate <store>` | Moves your secrets to another [store](settings.md#secret-store), such as `file`. |
| `obm config reload` | Has the engine read `config.toml` again, for where it can't see the file change, such as on a network drive. |
| `obm config validate` | Checks `config.toml` for errors without the engine. |
| `obm crashes list` | Lists the crash reports. |
| `obm crashes show [<number>]` | Shows a crash report, the newest unless you give its number. |
| `obm crashes report [<number>]` | Opens a new GitHub issue with a crash report filled in. |
| `obm diagnostics export` | Saves a zip of the logs, crash reports and more to attach to a bug report, as [Sharing diagnostics](files.md#sharing-diagnostics) describes. |
| `obm data remove` | Stops the engine and removes all of Open Backup Manager's data from this device, secrets included, as [Uninstalling](files.md#uninstalling) describes. It asks first. |
| `obm update` | macOS and Linux: updates `obm` and `obmd` to the newest version, as [Updates](updates.md) describes. |
| `obm --help` | Lists the commands, and `obm <command> --help` describes one. |

`obm status`, `obm remote list`, `obm config reload`, `obm config validate` and `obm crashes list` take `--json` too, to print what they found for scripts, as [For scripts](#for-scripts) describes.

## The engine

`obmd` runs the engine in the foreground with no UI, until you press ++ctrl+c++. Only one runs at a time for each data folder, and `obm` talks to it. It takes `--home` like `obm`, and `obmd --version` shows its version. On macOS and Linux, sending it SIGHUP has it read `config.toml` again, the same as `obm config reload`.

=== "Windows"

    The app starts the engine itself when it isn't running, and stops it when you quit the app. So `obmd` isn't on your PATH: it's in `%LocalAppData%\OpenBackupManager.App\current`. If you started the engine yourself, the app uses that one and leaves it running when you quit.

    To run the engine without the app, such as at sign-in, add `obmd` to Task Scheduler, with a trigger of At log on. By default, Task Scheduler doesn't start a task on battery power, and stops it when the computer is unplugged or after 3 days. Change these in the task's properties. On the Conditions tab, clear **Stop if the computer switches to battery power**, then **Start the task only if the computer is on AC power**. On the Settings tab, clear **Stop the task if it runs longer than**. The engine runs in a console window, and closing the window stops it. `obm service install` is only for macOS and Linux. On Windows, the app does its job.

=== "macOS"

    There's no app yet to start the engine for you. `obm service install` starts it now and whenever you sign in, through launchd, and starts it again if it fails. It runs until you sign out, and `obm service uninstall` stops it and takes it off. Or start `obmd` yourself, such as in a terminal you leave open. Closing the terminal doesn't stop it. Press ++ctrl+c++ first.

    macOS tells you it's added a background item, and lists it as `obmd` under Allow in the Background, in System Settings > General > Login Items & Extensions. Switching it off there stops the engine and keeps it from starting, and switching it on starts it again.

    If you've moved `obm` and `obmd` since, run `obm service install` again. With `--home`, each folder gets its own.

=== "Linux"

    There's no app yet to start the engine for you. `obm service install` starts it now and whenever you sign in, as a systemd user service, and starts it again if it fails. `obm service uninstall` stops it and takes it off. Or start `obmd` yourself, such as in a terminal you leave open. Closing the terminal doesn't stop it. Press ++ctrl+c++ first.

    The service runs while you're signed in. To keep it running when you're not, such as on a server, turn on lingering with `loginctl enable-linger`, and it starts when the computer does. Secret Service, if that's where your secrets are kept, is locked while you're not signed in with your password, so backups wait until it's unlocked. To keep them in a file instead, run `obm secrets migrate file`. `systemctl --user status openbackupmanager` shows how it's doing, and `journalctl --user -u openbackupmanager` what it printed. `systemctl --user reload openbackupmanager` has it read `config.toml` again, the same as `obm config reload`. For a service installed by an older version, run `obm service install` again first.

    If you've moved `obm` and `obmd` since, run `obm service install` again. With `--home`, each folder gets its own.

## Running as administrator or root

You don't need administrator or root rights for Open Backup Manager. It backs up your own folders. Run `obm` and `obmd` as yourself, from a normal terminal.

=== "Windows"

    If you start `obmd` in a terminal opened with "Run as administrator", it stops and asks you to use a normal terminal instead. Running as administrator, the engine would be out of reach of the tray app, and of `obm` in a normal terminal. `obm` itself works fine as administrator. If you start the Open Backup Manager app with "Run as administrator", it starts itself again normally when possible or exits with a message if it can't.

    When Windows only gives you administrator rights, such as over SSH, with the built-in Administrator account, or with UAC turned off, `obmd` runs as normal.

=== "macOS"

    `obm` and `obmd` won't run with `sudo` or `doas`. With sudo, the engine would run as root instead of you, and `obm` would look for root's engine instead of yours. Run them again without sudo.

    If you're signed in as root itself, that's fine: root gets its own engine, like any other user.

=== "Linux"

    `obm` and `obmd` won't run with `sudo`, or with `doas`, `pkexec` or `run0`. With sudo, the engine would run as root instead of you, and `obm` would look for root's engine instead of yours. Run them again without sudo.

    If you're signed in as root itself, that's fine: root gets its own engine, like any other user.

**In a container,** such as with Docker, it's Linux inside, whatever your computer runs, so the Linux tab applies. Containers often run as root, which is fine. The project's own image runs as a normal user, and you can choose which (see [Docker](docker.md)).

**To back up a whole computer or a server,** use a tool made for that, such as [restic](https://restic.net), [Kopia](https://kopia.io) or [rclone](https://rclone.org). Open Backup Manager is made for your own folders.

## For scripts

With `--json`, `obm status`, `obm remote list`, `obm config reload`, `obm config validate` and `obm crashes list` print what they found as JSON instead. New fields may be added. A script should ignore ones it doesn't know. The exit codes are the same as without it: 1 when `obm status` finds no engine, when `obm config reload` or `validate` finds an error in `config.toml`, or when any command couldn't do what it was asked. When there's nothing to print, such as when the engine isn't running, the error goes to stderr as usual and nothing goes to stdout. Check the exit code before reading it.

`obm status --json` prints something like this:

```json
{
  "version": "0.1.0",
  "processId": 4321,
  "started": "2026-11-04T09:12:44+00:00",
  "config": "/home/me/.config/openbackupmanager",
  "state": "/home/me/.local/state/openbackupmanager",
  "startedBy": "service",
  "secrets": {
    "store": "secret-service"
  },
  "configProblems": []
}
```

| Field | What it is |
| --- | --- |
| `version` | The engine's version. |
| `processId` | The engine's process ID. |
| `started` | When the engine started, with its offset from UTC. |
| `config` | The folder `config.toml` is in. |
| `state` | The engine's own folder. It's the same as `config` on Windows, or with `--home`. |
| `startedBy` | `app` for the app (quitting it stops the engine), `service` for its service, or `other`. |
| `secrets.store` | Where secrets are kept, as [`secret-store`](settings.md#secret-store) names it. Left out until one is chosen. |
| `secrets.file` | The file they're in, when `store` is `file`. |
| `secrets.fromEnvironment` | The environment variables giving secrets instead, such as `OBM_RCLONE_CONFIG_SECRET_FILE` in [Docker](docker.md#run-it). Left out when there are none. |
| `configProblems` | The errors and warnings in `config.toml`, from the engine's latest read of it. |
| `installed` | The version an update installed, such as a newer `.deb` or `.rpm`, while the engine still runs the one before it. Left out otherwise. |

It leaves out crash reports and remotes. `obm crashes list --json` and `obm remote list --json` have those.

`obm remote list --json` prints each remote in `config.toml`, in its order there:

```json
{
  "remotes": [
    {
      "id": "onedrive",
      "name": "OneDrive",
      "root": "Backups/",
      "status": {
        "id": "onedrive",
        "name": "OneDrive",
        "state": "running"
      },
      "type": "onedrive"
    }
  ]
}
```

| Field | What it is |
| --- | --- |
| `id` | Its `id` in `config.toml`. |
| `name` | Its `name` in `config.toml`. |
| `root` | Its `root` in `config.toml`: the folder on the remote that its backups go in, or empty for the whole remote. |
| `type` | rclone's type for it, such as `onedrive`. Left out until its rclone has started since the engine did. |
| `status` | How it's doing, as below. |

`status` has these fields:

| Field | What it is |
| --- | --- |
| `id` | Its `id` in `config.toml`. |
| `name` | Its `name` in `config.toml`. |
| `state` | `starting`, `running`, `retrying` once it's stopped or couldn't start, `needsSetup` (not tried again until `obm remote retry`), `stopped` by a bug, or `waitingForSecrets` while the secret store is locked. More may be added. |
| `reason` | Why it isn't running, as one of the reasons below. Left out while it's starting or running. More may be added. |
| `value` | What fills in the reason: rclone's log for `wrongPassword` and `configUnreadable`, the exit code for `exited`, the store as [`secret-store`](settings.md#secret-store) names it for `secretStoreLocked`, or the error's own message for `couldntStart` and `bug`. |
| `nextTry` | When one that's `retrying` or `waitingForSecrets` tries again, with its offset from UTC. |
| `message` | Why it isn't running, in English, for showing to people. |

| Reason | Why it isn't running |
| --- | --- |
| `noConfig` | It has no rclone config. |
| `noPassword` | The password for its rclone config isn't in the secret store. |
| `wrongPassword` | Its rclone config can't be read with the password in the secret store. |
| `configUnreadable` | rclone can't read its config. |
| `exited` | rclone stopped. |
| `couldntStart` | rclone couldn't start. |
| `bug` | A bug stopped it. |
| `secretStoreLocked` | The secret store is locked. It carries on once it's unlocked. |

`obm config reload --json` and `obm config validate --json` print the errors and warnings they found as `problems`. They're in the order they were found, and each has these fields:

```json
{
  "problems": [
    {
      "line": 4,
      "kind": "shouldBeTrueOrFalse",
      "isError": true,
      "value": "updates.prereleases",
      "message": "`updates.prereleases` should be true or false"
    }
  ]
}
```

| Field | What it is |
| --- | --- |
| `line` | The line it's on, or 0 when it's in an environment variable. |
| `kind` | What's wrong, as one of the kinds below. More may be added. |
| `isError` | `true` for an error, which stops the file being used, or `false` for a warning, which doesn't. |
| `value` | The setting, section or remote ID it's about, or for `toml`, what's wrong with the TOML. Left out when it's about none of these. |
| `envVar` | The environment variable it's in. Left out when it's in the file. |
| `message` | What's wrong, in English, for showing to people. |

| Kind | What's wrong |
| --- | --- |
| `toml` | The file isn't valid TOML. `value` says why. |
| `shouldBeTrueOrFalse` | The setting should be `true` or `false`. |
| `shouldBeWholeNumber` | The setting should be a whole number. |
| `shouldBeText` | The setting should be text in quotes. |
| `notAChoice` | The setting isn't one of the values it takes. |
| `versionTooLow` | `version` should be 1 or more. |
| `newerVersion` | A newer version of the app wrote the file. This version reads it, but won't change it. |
| `shouldBeTable` | The section should be written as `[section]`. |
| `shouldBeTableArray` | The section should be written as `[[section]]`. |
| `remoteNeedsId` | A `[[remotes]]` has no `id`. |
| `remoteIdNotValid` | A remote's `id` has something other than lowercase letters, digits and hyphens, is over 32 characters, or is `con`, `prn`, `aux`, `nul`, `com0` to `com9` or `lpt0` to `lpt9`, which Windows keeps for devices. |
| `remoteIdUsedTwice` | Two remotes have the same `id`. |
| `remoteNeedsRoot` | A remote has no `root`, the folder on it to use. An empty one, `root = ""`, is the whole remote. |
| `remoteNeedsName` | A remote has no `name`, or an empty one. |
| `unknownSetting` | It isn't a setting this version knows, such as a misspelt one. |
| `unknownSection` | It isn't a section this version knows. |

`obm crashes list --json` prints the crash reports newest first, or `[]` when there aren't any:

```json
[
  {
    "number": 1,
    "program": "engine",
    "file": "/home/me/.local/state/openbackupmanager/crashes/crash-20261104-091203-412-engine.txt",
    "heading": "obmd closed unexpectedly at 2026-11-04 09:12:03 +00:00",
    "summary": "System.InvalidOperationException: Something broke",
    "new": true
  }
]
```

| Field | What it is |
| --- | --- |
| `number` | Its number, from 1 for the newest. `obm crashes show` takes it. A new report moves the others down one. |
| `program` | `engine` or `app`. |
| `file` | The report's file. |
| `heading` | The report's first line: what closed and when, in English. |
| `summary` | The first line of what went wrong, in English or as the OS recorded it. |
| `new` | `true` if it hasn't been seen with `obm crashes show` or in the app. |

## Questions

When a command asks something, such as `obm data remove` asking before it removes anything, you choose with the arrow keys and can type to search. Set `OBM_ACCESSIBLE_PROMPTS=1` for plain questions instead, asked a line at a time with no animations. They work better with screen readers and braille displays. They're plain anyway in a terminal that can't redraw, where `TERM` is `dumb`. A script can't answer questions. It passes their options instead, such as `--yes`.

## Options

`--home <folder>` keeps everything in that folder instead of the usual ones, the same as setting the `OBM_HOME` environment variable. See [Files and folders](files.md).

=== "Windows"

    `obm` and `obmd` find each other by a name made from the folder, so its path can be as long as Windows allows.

=== "macOS"

    The folder's path can't be longer than about 87 characters, or fewer if it has accented or non-Latin letters, because the engine's socket goes in it and macOS limits how long a socket's path can be. If it's too long, `obmd` says so, and `obm` says the engine isn't running.

=== "Linux"

    The folder's path can't be longer than about 91 characters, or fewer if it has accented or non-Latin letters, because the engine's socket goes in it and Linux limits how long a socket's path can be. If it's too long, `obmd` says so, and `obm` says the engine isn't running.
