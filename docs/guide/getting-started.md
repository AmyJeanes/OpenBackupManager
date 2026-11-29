# Getting started

Open Backup Manager backs up your folders and keeps them in sync with cloud storage, a NAS or another drive. This page gets it installed and shows where things are.

## Install it

=== "Windows"

    1. Download `OpenBackupManager.App-win-x64-Setup.exe` from the [releases on GitHub](https://github.com/AmyJeanes/OpenBackupManager/releases), or `OpenBackupManager.App-win-arm64-Setup.exe` for an Arm PC. It needs Windows 10 version 1809 or later.
    2. Run it. There's nothing to choose: it installs for you only, and doesn't need administrator rights.
    3. The app starts in the tray, by the clock, and starts again each time you sign in.

    !!! warning "If Windows won't run it"

        Setup isn't signed yet, so Windows may say "Windows protected your PC". Check it first, as below, then choose **More info**, then **Run anyway**. If Smart App Control is on, Windows blocks it outright, and there's no way to allow it.

    !!! tip "Check it first"

        You can check a download came from the project's build unchanged before you run it. See [Checking a download](checking-downloads.md).

=== "macOS"

    There's no app for macOS yet, but the command line, `obm`, and its engine, `obmd`, are ready to download.

    1. Download `OpenBackupManager-<version>-osx-arm64.tar.gz` from the [releases on GitHub](https://github.com/AmyJeanes/OpenBackupManager/releases), or `OpenBackupManager-<version>-osx-x64.tar.gz` for an Intel Mac.
    2. Unpack it into a folder of its own, and link `obm` and `obmd` into a folder on your PATH, such as `~/.local/bin`:

        ```
        mkdir -p ~/.local/share/openbackupmanager ~/.local/bin
        tar -xzf ~/Downloads/OpenBackupManager-<version>-osx-arm64.tar.gz -C ~/.local/share/openbackupmanager
        ln -sf ~/.local/share/openbackupmanager/obm ~/.local/share/openbackupmanager/obmd ~/.local/bin/
        ```

        On an Intel Mac, unpack `OpenBackupManager-<version>-osx-x64.tar.gz` instead. If macOS asks whether Terminal can access your Downloads folder, allow it. If `obm --version` isn't found after that, add `export PATH="$HOME/.local/bin:$PATH"` to `~/.zshrc` and open a new terminal.

    3. Start the engine with `obm service install`, which keeps it running from when you sign in, or with `obmd` in a terminal. See [The engine](command-line.md#the-engine).

    To update later, run `obm update`.

    !!! warning "If macOS won't open them"

        A browser marks what it downloads as quarantined, and macOS won't run a quarantined program that isn't signed by Apple. These aren't signed yet. If it says "“obm” Not Opened" and that Apple could not verify it's free of malware, remove the quarantine:

        ```
        xattr -dr com.apple.quarantine ~/.local/share/openbackupmanager
        ```

        Downloading with `curl` instead leaves nothing to remove:

        ```
        curl -L -o ~/Downloads/OpenBackupManager-<version>-osx-arm64.tar.gz https://github.com/AmyJeanes/OpenBackupManager/releases/download/v<version>/OpenBackupManager-<version>-osx-arm64.tar.gz
        ```

        On an Intel Mac, use `osx-x64` in both places.

    !!! tip "Check it first"

        You can check a download came from the project's build unchanged before you run it. See [Checking a download](checking-downloads.md).

=== "Linux"

    There's no app for Linux yet, but the command line, `obm`, and its engine, `obmd`, are ready to download from the [releases on GitHub](https://github.com/AmyJeanes/OpenBackupManager/releases), for Debian 12, RHEL 9 and anything newer. On an Arm computer, such as a Raspberry Pi with a 64-bit system, use the `linux-arm64` downloads. The `linux-x64` ones need a processor from about 2009 or newer (x86-64-v2).

    1. Download the `.deb` for Debian and Ubuntu, or the `.rpm` for Fedora and RHEL, and install it:

        ```
        sudo apt install ./OpenBackupManager-<version>-linux-x64.deb
        sudo dnf install ./OpenBackupManager-<version>-linux-x64.rpm
        ```

    2. Start the engine with `obm service install`, which keeps it running from when you sign in, or with `obmd` in a terminal. See [The engine](command-line.md#the-engine).

    To update, install a newer package. The service restarts the engine into it, while an engine you started yourself runs the old version until you restart it.

    On other distros, unpack the tarball into a folder of its own instead, and link `obm` and `obmd` into a folder on your PATH, such as `~/.local/bin`:

    ```
    mkdir -p ~/.local/share/openbackupmanager ~/.local/bin
    tar -xzf ~/Downloads/OpenBackupManager-<version>-linux-x64.tar.gz -C ~/.local/share/openbackupmanager
    ln -sf ~/.local/share/openbackupmanager/obm ~/.local/share/openbackupmanager/obmd ~/.local/bin/
    ```

    If `obm --version` isn't found after that, add `export PATH="$HOME/.local/bin:$PATH"` to `~/.bashrc` and open a new terminal. The tarball needs ICU and OpenSSL 3 or newer, which desktop distros already have. On a minimal install, add them with your package manager, such as `sudo apt install libicu72 libssl3` on Debian 12, or `sudo dnf install libicu openssl-libs` on RHEL and Fedora. To update later, run `obm update`.

    On a NAS or home server, you can run the engine in Docker instead. See [Docker](docker.md).

    !!! tip "Check it first"

        You can check a download came from the project's build unchanged before you run it. See [Checking a download](checking-downloads.md).

## Where your settings are

Your settings are in `config.toml`, and changes apply as soon as you save. See [Settings](settings.md) for what each one does and which systems it works on.

=== "Windows"

    ```
    %LocalAppData%\OpenBackupManager\config.toml
    ```

=== "macOS"

    ```
    ~/.config/openbackupmanager/config.toml
    ```

=== "Linux"

    ```
    ~/.config/openbackupmanager/config.toml
    ```

## How it fits together

```mermaid
flowchart LR
    tray[Tray app] --> engine[(Engine, obmd)]
    cli[obm] --> engine
```

The engine does the work in the background, and `obm`, the command line, talks to it to show what it's doing.

=== "Windows"

    The tray app talks to the engine too. It starts the engine for you, and when you quit, it stops the engine if it was the one that started it.

=== "macOS"

    There's no tray app yet, so you start the engine yourself, or have `obm service install` keep it running. See [The engine](command-line.md#the-engine).

=== "Linux"

    There's no tray app yet, so you start the engine yourself, or have `obm service install` keep it running. See [The engine](command-line.md#the-engine).

??? question "Do I need to run it as administrator?"

    No. It backs up your own folders. Run it as yourself. See [Running as administrator or root](command-line.md#running-as-administrator-or-root).

