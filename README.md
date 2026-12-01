# ToolBox

ToolBox installs command-line tools and portable applications from YAML manifests. It can also run long-lived processes, including programs you already have on your PATH. Windows x64 and Linux x64 are supported, including WSL2. Each environment has its own installed tools and agent.

## Install

Install the x64 .NET 11 runtime, then run the installer as your regular user. The Linux download uses `curl` and `sha256sum`.

**Windows PowerShell or PowerShell 7**

```powershell
iex (irm https://github.com/vvladz/ToolBox/releases/latest/download/install.ps1)
```

**Linux or WSL2**

```sh
curl -fsSL https://github.com/vvladz/ToolBox/releases/latest/download/install.sh | sh
```

The script verifies the release checksum and runs `toolbox install`. This registers agent startup and daily package updates where supported, applies your existing manifests, then starts the agent. To upgrade ToolBox itself, run the installer again.

ToolBox and the commands your manifests expose are installed in `%LOCALAPPDATA%\ToolBox\bin` on Windows and `~/.local/bin` on Linux. If the directory is missing from your PATH, the installer prints the path to add. You can also use the full executable path.

To install a binary downloaded from GitHub Releases, run `.\toolbox-win-x64.exe install` or `./toolbox-linux-x64 install`. [GitHub Releases](https://github.com/vvladz/ToolBox/releases/latest)

## Install your first tool

Save the following as `jq.yaml` in your manifest directory. On Windows the directory is `%APPDATA%\ToolBox\tools\`. On Linux it is `~/.config/toolbox/tools/`, or `$XDG_CONFIG_HOME/toolbox/tools/` when configured. The directory can be a symlink or a Windows junction to your dotfiles.

```yaml
package:
  source:
    type: github
    repo: jqlang/jq
    asset: "jq-${OS}-amd64*"
  expose:
    jq: "jq-${OS}-amd64"
```

```sh
toolbox apply
jq --version
```

The file name gives the tool its ID, `jq`. The `expose` entry makes the downloaded binary available as `jq` on either platform.

## Manage tools and processes

| Command | What it does |
| --- | --- |
| `toolbox install` | Install or repair ToolBox for your account, register tasks, apply manifests and start the agent. |
| `toolbox list` | Show manifests, installed versions and configuration errors. |
| `toolbox apply` | Install missing packages and apply the current manifests using installed versions. |
| `toolbox update [id]` | Apply manifests and check package sources for updates. Supply an ID to update one tool. |
| `toolbox status` | Show managed processes and their PIDs. |
| `toolbox start <id>`, `toolbox stop <id>`, `toolbox restart <id>` | Start, stop or restart a process through the running agent. |

To remove a tool, delete its YAML file and run `toolbox apply`. A full `update` also removes its managed process, published commands and installed package. A broken manifest link or unreadable configuration produces an error. Keep application data that should survive an update outside the versioned package directory.

Start the agent in the background with `toolbox agent start`, or run it in the current terminal with `toolbox agent run`. Ctrl+C in the foreground stops the agent and its managed processes. Use `toolbox agent monitor [id]` to follow new output from another terminal. Ctrl+C there disconnects the monitor. The agent also supports `status`, `stop` and `restart`.

## Manifests

Use one `.yaml` file per tool. Its file name without the extension is the tool ID. For example, `Watcher.yaml` has ID `Watcher`. ID lookup is case-insensitive on Windows and case-sensitive on Linux. A manifest can declare a `package`, a `process`, or both. Relative paths start in the original manifest's directory, including when it is linked.

When upgrading from v0.1.3 or earlier, rename `.yml` files to `.yaml` and update any `ref` paths that point to them. On Linux, use the previous lowercase ID as the file name to keep an existing installation under that ID.

A file containing only `ref: ../manifests/jq.yaml` refers directly to a full manifest. The entry in the tools directory supplies the ID. The `ref` path is relative to that entry. Build scripts, other relative paths and `${MANIFEST_DIR}` use the full manifest's directory. If the target is unavailable, `apply` reports an error and keeps the installed tool.

### Package sources

| `package.source.type` | Fields | What gets installed |
| --- | --- | --- |
| `github` | `repo`, optional `version`, `asset`, `token`, `sha256` | A GitHub release asset. The default version is `latest`. Use a tag to pin a release or an asset name or glob to select one match. |
| `download` | `url`, optional `sha256` | A file from an HTTP(S) URL. Updates use available cache headers and compare content. |
| `local` | `path`, optional `sha256` for a file | A local executable, archive or directory. Updates compare content. |
| `script` | A build recipe, optional `env` | The contents of the recipe's output directory. An update runs the recipe again. |

ToolBox accepts standalone binaries and ZIP or tar.gz archives (including `.tgz`). Use `package.expose` to map a command name to an executable inside the package. Give its relative path or a unique file name. On Windows, `my-tool` also matches `my-tool.exe`. ToolBox checks command ownership before publishing a version. A failed download, checksum or build leaves the previous version available.

### Application menu shortcuts

Use `package.shortcuts` to map a display name to an executable inside the package. The same target lookup works as for `expose`. A package can publish a menu shortcut, a terminal command, or both.

```yaml
package:
  source:
    type: local
    path: ../packages/viewer.zip
  shortcuts:
    Image Viewer: bin/Viewer
```

On Windows, `apply` creates `ToolBox\Image Viewer.lnk` in the current user's Start menu. It opens `bin/Viewer.exe` with its own icon. On Linux, `apply` creates a `.desktop` entry in `$XDG_DATA_HOME/applications` (normally `~/.local/share/applications`) that opens `bin/Viewer`. Both launch the active executable directly with its directory as the working directory.

An update retargets the existing menu entry. Removing the shortcut or its manifest removes the managed entry on the next `apply`. ToolBox reports a conflict if an existing shortcut belongs to another application.

### Build recipes

An inline recipe has `shell` and `run`. To run a separate script, use `file` with a path relative to the manifest and specify `shell` if it needs an interpreter. Put a shared recipe directly in `source`, or select one per OS as shown below. WSL2 selects `linux`.

```yaml
package:
  source:
    type: script
    env:
      PROJECT: "${MANIFEST_DIR}/../src/Watcher/Watcher.csproj"
    scripts:
      windows:
        shell: pwsh
        file: ../src/Watcher/build.ps1
      linux:
        shell: sh
        file: ../src/Watcher/build.sh
  expose:
    watcher: Watcher
```

Recipes run as your user in `TOOLBOX_WORK`. Write the complete package to `TOOLBOX_OUTPUT` and exit with code zero. For example, a shell recipe can run `dotnet publish "$PROJECT" -c Release -o "$TOOLBOX_OUTPUT"`. The recipe also receives `TOOLBOX_CONFIG` (the manifest path), `TOOLBOX_OS`, `TOOLBOX_ARCH` and `TOOLBOX_RID`. A platform recipe's `env` overrides entries in `source.env`. The shell interprets the `run` body. Use build scripts and sources you trust.

### Processes, variables and secrets

```yaml
vars:
  project: "${HOME}/projects/Monitor/Monitor.csproj"
process:
  command: dotnet
  args: ["run", "--project", "${vars.project}"]
  env:
    API_KEY: "${secrets.monitor.api_key}"
  autostart: true
  restart: on-failure
```

`process.command` accepts an executable path, a published command or a program on PATH. Pass each argument as a separate `args` entry. `working_directory` defaults to the manifest directory. `env` adds variables to the child's inherited environment.

`autostart` defaults to `false` and determines whether the process should run at agent startup and when its manifest is applied. A manual `start` or `stop` lasts until the next application of that manifest or a new agent start. The `restart` policy applies when a process exits on its own. Choose `never` (default), `on-failure` for nonzero exit codes, or `always`. The defaults for `restart_delay` and `stop_timeout` are 2 and 5 seconds respectively. Updating a package restarts running consumers whose executable changed. A startup failure appears in `toolbox status`.

Windows tracks ordinary descendants in a Job Object. A child that explicitly breaks away can outlive the agent. Linux stops managed process groups during an orderly shutdown. An agent crash can leave group members running.

Manifests can reference `${vars.name}`, `${env.NAME}`, `${HOME}`, `${MANIFEST_DIR}`, `${OS}` (`windows` or `linux`) and `${ARCH}` (`x64`). For `${secrets.monitor.api_key}`, place `{"monitor":{"api_key":"your-key"}}` in `secrets.json` beside the `tools` directory. Keep this plaintext file in a private user directory. A GitHub source can use a secret in `source.token`. ToolBox redacts resolved secrets from its own diagnostics. Child output appears in the monitor as written.

## Agent startup and scheduled package updates

On Windows, `toolbox install` registers two Task Scheduler tasks for the current user. One runs `toolbox agent start` at logon. The other runs `toolbox update` daily at **03:00 local time** to update packages declared in your manifests. Reinstalling updates the same tasks.

On Linux, `toolbox install` registers a systemd user service for the agent and a timer on the same schedule. Missed runs are skipped. In WSL2 the timer needs a running distribution and user manager. If user systemd is unavailable, the installer starts the agent directly for the current session. Use `toolbox agent start` at subsequent logins and `toolbox update` for package updates.

For local builds, tests and releases, see [Contributing](CONTRIBUTING.md).
