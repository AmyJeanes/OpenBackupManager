# Contributing

Thanks for your interest. Open Backup Manager is early and has one maintainer. Please open an issue before starting anything bigger than a small fix, so we can agree the approach first.

Open Backup Manager is a cross-platform backup and two-way sync app. Our own sync engine plans every change; rclone, run as a supervised `rclone rcd`, only moves the bytes.

## Making a change

- **One focused change per pull request**, small enough to review in one sitting: a feature slice, a fix, a refactor or a set of tests. No large scaffolds or dumps of generated code.
- **Green before review.** Build, tests and format checks pass. CI runs them on every pull request.
- **Check the Windows app by hand.** Changes to its windows or tray also need the [checks by hand](docs/design/windows-app.md#checking-by-hand), since CI can't see display scaling or effects.
- **Update the design doc.** Each area of the app has `docs/design/<area>.md` once it's built. It records what the code can't show: decisions and why, rejected alternatives, accepted limits that shouldn't be "fixed", and traps. Read it before changing that area, and update it in the same pull request. [Design docs](docs/design/README.md) says what goes in one.
- **Update the user guide.** If a change affects what people see or do, update its page in [`docs/guide/`](docs/guide/README.md) in the same pull request. A new page also goes in `nav` in `docs/zensical.toml`, or it's left out of the site's sidebar.

## Real data stays safe

- Never point a development build at folders or accounts you care about. Use a test account or a throwaway folder.
- Nothing private goes in the repo: no secrets, tokens, personal paths or real file names.
- Keep tokens and passwords in Core's `Secret`, which prints and logs as `***`, and never log what its `Reveal` returns.

## Build and test

```sh
dotnet build OpenBackupManager.slnx
dotnet test OpenBackupManager.slnx
dotnet format whitespace OpenBackupManager.slnx
dotnet format style OpenBackupManager.slnx --severity info
dotnet format analyzers OpenBackupManager.slnx
```

- `dotnet test` is safe to run on your own computer. Tests that take over the desktop or change the system, such as the Windows UI tests, the Credential Manager tests and those that crash `obmd`, are in the `Sandbox` category and only run when picked. CI runs them with `dotnet test OpenBackupManager.slnx --filter TestCategory=Sandbox`; to run them yourself, use Windows Sandbox or a computer you don't mind them using. A new test like that needs both `[Explicit]` and `[Category("Sandbox")]` on its class or method, since NUnit only runs an explicit test when the filter picks the class or method that has the attribute. Leave a Sandbox class out of the build with `#if` on an OS it doesn't run on, rather than using `[Platform]`, since a class NUnit skips stops the filter running any explicit test in its project.
- On macOS and Linux, the solution leaves out the Windows-only projects (those with `.Windows` in their names), because WinUI only builds on Windows.
- Helpers that more than one test project uses, such as `FakeHttp` (it answers like rclone or a web server), go in `tests/OpenBackupManager.Testing` rather than being copied.
- On Linux, the Secret Service tests start a D-Bus bus and GNOME Keyring of their own, so they never touch your keyring. They need `dbus-daemon`, `gnome-keyring`, `secret-tool` (in `libsecret-tools` on Debian and Ubuntu) and `busctl` (in `systemd`).
- The first build downloads rclone and checks its signature, so it needs internet access. After that it's cached; see [Bundled rclone](docs/design/rclone-bundling.md).
- `tools/Publish-App.ps1` publishes the programs as they ship, compiled with NativeAOT, which needs a C++ toolchain: Visual Studio's Desktop development with C++ workload on Windows, with its ARM64 build tools for ARM64, Xcode's command line tools on macOS, or clang on Linux. Building and testing don't. CI tests the published programs. You can too, by publishing with `-Configuration Debug` and setting `OBM_TEST_PUBLISHED` to the folder.
- Run `git config core.hooksPath .githooks` once per clone. The hooks then format staged C# files, check staged comments fit in 120 characters, and update the user guide's Settings page when the settings change. A commit that names its files, such as `git commit -- file.cs`, is only checked, because git wouldn't keep the hook's changes in what's staged.
- Style is auto-fixed, so style rules are suggestions. Rules that can't be auto-fixed, such as naming, are warnings, and warnings are errors.
- Fix warnings rather than suppress them. When suppressing is right, add a comment saying why: a `#pragma` for a one-off case, or `.editorconfig` for a rule that doesn't fit the project.
- Text people see goes in `src/OpenBackupManager.ViewModels/Strings.resx`, or Core's own `Strings.resx` for what Core tells people, such as problems in `config.toml`, never straight into code or XAML, so it can be translated. Code reads it as `Strings.Key`, with `Text.Format` for placeholders, and XAML binds to it with `{x:Bind res:Strings.Key}`. Logs, diagnostics and `obm`'s and `obmd`'s output stay in English, so they can be searched for, scripts can rely on them and support requests stay readable. Only the apps' UI is translated.
- Everything the programs show, print or log, and code comments, don't end with a full stop. A longer one can have full stops between its sentences, just not after the last. Only the docs, such as the user guide, are written in paragraphs that keep them.
- In what the programs show, print or log, commands, options, file names, environment variables and setting names go in backticks, as they do in the docs, such as "Set it up again with `obm remote add --id nas`". Paths and values filled in as it runs don't. Nor does a command on a line of its own, which is there to be copied.
- Keep sentences short and plain. Don't tack a reason onto the end with ", as": give it its own sentence, use "because", or leave it out if it's obvious. Don't run on with ", so" into what to do next either: "The app is running. Quit it from its tray icon first" rather than "The app is running, so quit it from its tray icon first". A ", so" is fine when the result it gives is the point, such as "couldn't download it, so nothing was changed".
- Comment lines fit in 120 characters. The hook and CI check this. Shorten a comment that's over before wrapping it. A line that's only a long link is fine.
- Don't destructure objects in log messages with `{@value}`. NativeAOT doesn't support it, so it only logs the object's `ToString()`. Log the values you need instead.
- Package versions live in `Directory.Packages.props`.
- Each download's `THIRD-PARTY-NOTICES.txt` starts with the hand-written one in the repository, for what isn't a NuGet package, such as rclone. `tools/Publish-App.ps1` then adds every NuGet package the programs ship, with `tools/NoticesGen`. A package under a licence with no text in `tools/NoticesGen/Licences` stops publishing: check the licence lets us ship it, then add its standard text there, named for its SPDX expression as the package's nuspec gives it, such as `MIT.txt`, `Apache-2.0.txt` or `MIT OR Apache-2.0.txt`.
- The Windows UI tests start the app, click and press keys. Leave the mouse and keyboard alone while they run. They move the dev build's tray icon from the hidden icons onto the taskbar, where it stays. The elements they look for need an `x:Name`, which UI Automation reports as the element's ID; `AutomationProperties.AutomationId` is only for elements without one. The install and update test replaces the installed app. It only runs when picked, such as by CI: see [Trying updates locally](docs/design/windows-app.md#trying-updates-locally).

## The user guide's site

The guide in `docs/guide/` is published to [amyjeanes.github.io/OpenBackupManager](https://amyjeanes.github.io/OpenBackupManager/) by [Zensical](https://zensical.org) each time `main` changes. CI builds it on every run, and fails on a broken link or anchor. To preview it as you edit, with Python 3.11 or newer:

```sh
python -m venv docs/.venv
docs/.venv/Scripts/pip install --require-hashes -r docs/requirements.txt
docs/.venv/Scripts/zensical serve -f docs/zensical.toml
```

Then open http://localhost:8000. On macOS and Linux, it's `docs/.venv/bin` instead of `docs/.venv/Scripts`.

- Pages can use Zensical's [Markdown extras](https://zensical.org/docs/authoring/markdown/), such as [tips and warnings](https://zensical.org/docs/authoring/admonitions/) and [tabs](https://zensical.org/docs/authoring/content-tabs/). GitHub shows them as plain text, so the site is where the guide is read.
- Zensical and what it needs are locked with hashes in `docs/requirements.txt`. To change them, edit `docs/requirements.in` and run the `pip-compile` command in the lock file's header, from `docs/`, with `pip-tools` installed.
- The settings in `docs/guide/settings.md` are made from the list in [`Settings.cs`](src/OpenBackupManager.Core/Configuration/Settings.cs), between the `generated:settings` markers. A new setting goes in that list as well as `AppConfig`, and a test fails until it's in both. Then run `dotnet run --project tools/DocsGen` to update the page. The pre-commit hook does this too. CI fails if the page is out of date.

## Commits

Mark AI-assisted commits with an `Assisted-by: <tool> (<model>)` trailer, such as `Assisted-by: Claude Code (Claude Opus 5.5)`. AI tools aren't authors, so don't add a `Co-Authored-By` trailer for them.

## How this project uses AI

- **What AI does here:** drafts code, tests and docs for a step the maintainer has agreed, researches options and reviews diffs.
- **What it doesn't do:** decide scope or design, decide anything about what gets deleted or overwritten or which way a change syncs, approve its own work, or push, tag or release.
- **What every change passes:** the maintainer reads the whole diff before it's committed, the build treats warnings as errors, formatting and tests are checked, and CI runs on Windows, Linux and macOS.
- **How to check:** AI-assisted commits carry an `Assisted-by` trailer, and each area's design doc in `docs/design/` records its decisions and the alternatives that were rejected.
- **Limits:** AI-assisted code can have subtle bugs, and so can hand-written code. Review and tests are what we rely on, not the tool.

The rules below apply to the maintainer as well.

## AI-assisted contributions

AI-assisted contributions are welcome if you understand them, can defend them and take responsibility for them.

- **Read every line.** Before opening a pull request, build it, run the tests, and make sure you can answer review questions without going back to the tool.
- **Disclose it.** The pull request template asks which tools you used and what they did. Disclosure helps review and isn't held against you; hiding it is what gets pull requests closed.
- **Write to people yourself.** Pull request descriptions, issues and replies to review should be in your own words. Translation and grammar help are fine. If you quote AI output, mark it as such.
- **No autonomous agents.** Don't let an agent open pull requests or issues, or post comments, on its own.
- **Keep the tests honest.** Don't weaken, skip or delete tests to make them pass.
- **Data safety gets extra care.** Changes to what gets deleted, overwritten or synced in which direction, to how rclone is called, or to credential handling need an agreed issue first.
- **Reports found with AI** must be reproduced by you and written up in your own words. See [SECURITY.md](SECURITY.md) for vulnerabilities.

Pull requests that don't follow these rules may be closed without a detailed review. Repeated or deceptive ones lead to a block.

## Licence

By contributing, you confirm you have the right to submit your contribution under the [MIT licence](LICENSE), whether or not AI tools were used.

## Conduct

Everyone taking part follows the [code of conduct](CODE_OF_CONDUCT.md).
