# Huginn

A small, cross-platform desktop monitor for the things that need you now:
pull requests waiting on your review, builds that have failed, app crashes,
and services that are failing, slow or silent. Desktop toasts and a taskbar
badge make them hard to miss, and it can answer an AI coding agent asking
what is currently broken.

Each source is independent. Configure one and the rest stay out of the way.

Built on [Avalonia](https://avaloniaui.net/) and .NET 10.

## Features

- **Pull request monitoring**: your assigned reviews, your own PRs, and
  status-by-priority sections: ready to complete, blocked (a failed or stalled
  gate, or a merge conflict), missing reviewers, autocomplete off, awaiting
  review, plus a separate group for your active PRs and one for items you've
  acknowledged. Ready to complete is Azure DevOps' own verdict: every blocking
  policy passed, a clean merge, not a draft. A team that arranges votes itself
  can exempt the reviewer policies, under Settings, Azure DevOps.
- **Build failure monitoring**: every pipeline and branch where one of your
  builds failed, plus any pipelines you choose to watch. Each card shows where
  the branch stands now: its newest failure, whoever ran it, until a later run
  passes. A failure whose rerun is in flight is de-escalated to a warning
  section.
- **Crash monitoring** (Sentry): unresolved issues seen in the last 14 days.
  Alerts come first: issues that are new to Sentry, have returned after being
  resolved, or have outgrown a mute. Below them are the ten crashes that have
  reached the most people, ranked over the last 14 days or over all time by a
  switch in the pane, and then warning and info reports, which the app sends
  on purpose and which are never ranked against a crash. Every card gives
  both reaches, e.g. "1,353 users since Apr 13 · 308 in 14d", plus a
  sparkline of the last 24 hours and a phrase for its shape, so a constant
  drip reads differently from a single burst. Ranked now, the list puts the crashes reaching
  most people on the current releases first and folds away those only older
  releases have.
- **Now strip**: one line per current release and one for the server, worst
  first, under a single word: all clear, watch or act now. The current
  release of each app and platform is the newest one Sentry has seen this
  week, judged by its crash-free share against the previous release at the
  same age, the people crashing per day, and its worst crash. Red means bad
  and nobody on it: a crash someone has, or whose fix is merged, is amber. The
  server line names the newest deploy tag, and a failure that started after
  it is red. Where the server puts its commit in `application_Version`, e.g.
  `1.0.0+82d1d71…`, the line names the build answering now. Tags under the
  first deploy prefix mark whole deploys and the rest partial ones, and a
  service still on an older deploy's build an hour after a whole one turns it
  amber. A partial deploy may leave a service alone, and a build no older tag
  names is only named. Turning red raises a toast, and the taskbar badge takes the color.
- **Fix status from notes**: a crash whose Sentry notes name a pull request
  in Azure DevOps' own syntax, `!123`, reads as in progress, fixed but not
  released, or released, once the merge is on the branch releases ship from.
  One released and still crashing on the current release says so. A note
  line `Blocked: <reason>` marks a fix that waits on something outside the
  team, such as an upstream release, and the card names the reason until a
  newer note says `Unblocked` or the fix is merged.
- **Service monitoring** (Azure Application Insights): failing routes, slow
  routes at the 95th percentile, failing dependencies, exceptions thrown
  outside any failed request, and resources that have gone silent. Ordered by severity rather than raw magnitude, and
  failures name their result codes. Rules are judged on requests actually
  recorded rather than on counts scaled up by sampling, and what is too thinly
  recorded to judge is held back in sight rather than dropped. Each card says
  what it rests on: how much was recorded, the users seen failing, and when it
  last failed. One that has not failed since the newest deploy, or for a day,
  and for longer than its own usual gaps between failures over the last 30 days
  (so a weekly job is not taken for one that has stopped), is folded into a Stopped group at the foot of the pane and left out of the
  server's health, and moves back up if it fails again. Opening one lands in the portal on the query behind it: the
  failed requests of a failing route, with any exception and stack trace
  beside them, and percentiles over the window for a slow one.
- **Honest empty panes**: every pane says when it was last checked, and a
  pane whose source cannot answer says so instead of looking calm. An empty
  list from a broken source is the one thing a monitor must not get wrong.
- **Desktop notifications**: one per source per check, summarized. Ten new
  items produce one toast naming the count and what is in it, not ten toasts.
- **Taskbar / dock badge**: count of items needing attention, with
  acknowledged and approved items excluded. Red is kept for a release or the
  server needing action and amber for one to watch; on macOS, where the dock
  draws every badge red, a "!" marks the first.
- **Launch at login**: Windows registry `Run` key on Windows, LaunchAgent on
  macOS.
- **Auto-update** via [Velopack](https://velopack.io) against GitHub
  Releases. Checks at startup and every 30 minutes thereafter; new versions
  download in the background and apply on next launch, or you can install
  immediately from the **Updates** section in Settings.

## Installing

Grab the latest installer from the
[Releases page](https://github.com/malforge/Huginn/releases/latest).

### Windows

1. Download the file ending in `win-Setup.exe`.
2. Run it. Windows SmartScreen will warn that the app is from an unknown
   publisher, which is expected, because Huginn isn't code-signed (it's a
   free, open-source personal project, and code-signing certificates cost
   real money). Click **More info**, then **Run anyway**.
3. The installer runs and Huginn starts.

### macOS

1. Download the installer for your Mac:
   - **Apple Silicon** (M1, M2, M3, M4): the file with `osx-arm64` in the name.
   - **Intel**: the file with `osx-x64` in the name.

   Not sure which you have? Click the Apple menu → **About This Mac** and
   look at the **Chip** or **Processor** line.

2. Open the downloaded `.pkg`. macOS will block it because the app isn't
   signed with an Apple Developer ID, which is expected, for the same reason
   as Windows above. In the warning, click **Done** (or **Cancel**), **not
   "Move to Trash"**, which deletes the installer you just downloaded.
3. Open **System Settings → Privacy & Security** and scroll down to the
   **Security** section. You'll see a note that Huginn was blocked, with an
   **Open Anyway** button: click it, authenticate, then confirm **Open** in
   the dialog. Follow the installer prompts.

Once installed, future updates download and apply themselves the next time
you launch the app, and you don't need to repeat any of this.

## First-time setup

When you first launch Huginn, the Settings panel opens automatically.

Each connection is separate, and you only need the ones you want. Every
credential below is stored in Windows Credential Manager (DPAPI-encrypted) or
the macOS Keychain, never in a settings file.

### Azure DevOps

1. **Organization & Project**: the values from your DevOps URL
   `https://dev.azure.com/{Organization}/{Project}`.
2. **Personal Access Token**: click "Open the token settings page ↗" in
   Settings. Create a token with **Code → Read** and **Build → Read** scopes,
   then paste it.
3. **Test connection**, then pick any pipelines you want watched.

### Sentry

1. **Organization**: your Sentry organization slug.
2. **Region URL**: EU-resident organizations answer on a regional host rather
   than `sentry.io`; the org settings page shows which region yours is in.
3. **Auth token**: click "Open the auth tokens page ↗". Read scopes are
   enough: `org:read`, `project:read`, `event:read`.
4. **Test connection**, then tick the projects to watch. Nothing is watched
   until you choose something.

### Application Insights

1. **Sign in** with your own Azure account. Sign-in opens your system browser
   and waits for it to come back, so finish it there.
2. Huginn then lists only the resources you personally have access to, so
   nothing here is shared between people. Tick the ones to watch.

Settings are saved when you close the panel or the window, so an edit
interrupted by a restart is not thrown away.

### Sharing settings with colleagues

Under Settings, General, **Copy to clipboard** or **Save to file…** exports
the setup a team shares: the connections, watched pipelines, Sentry projects
and Application Insights resources, deploy tags and held-back subjects. It
never holds a token, nor anything set for one person, such as mutes, flags or
notifications. A setting left empty or at its default is left out, and so is
a self-hosted Sentry address: an import sends the receiver's Sentry token to
the address it names, so only sentry.io regions are taken.

A colleague uses **Import from clipboard** or **Import from file…**, checks
the list of settings that would change, and applies it. Always-shown subjects
are added to theirs and never removed. Their own tokens and
sign-ins stay as they are, and Application Insights still lists only the
resources their own account can read.

## Building from source

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
./deploy.ps1
```

This produces a self-contained, trimmed single-file executable under
`./deploy/`. End-user installs should use the GitHub Releases artifacts
above, because they bundle Velopack so auto-updates work; the `deploy.ps1` output
is for local development only.

## Asking Huginn from an agent

Huginn publishes what the dashboard is showing to `state.json`, beside its settings, after every
poll. It can also serve that over [MCP](https://modelcontextprotocol.io), so a coding agent can ask
what is currently broken instead of being told.

Open **Settings -> Agents** and press **Register with Claude Code**. That writes your own Claude
configuration, for your user rather than the folder Huginn happened to launch from. Claude Code then
reaches the running app over HTTP at `http://localhost:38457/mcp`, with a token Huginn hands it when
registering. An update restarts Huginn, and Claude Code reconnects to it on its own. A registration
made by an older Huginn, which has Claude Code start Huginn itself, is moved over to this address
when Huginn starts.

Claude Code connects when a session starts. If Huginn is not running yet, it retries for a few
seconds and then gives up for that session, so start Huginn first, or run `/mcp` in the session
once Huginn is up. A tool call that takes longer than Claude Code's 60 seconds is abandoned by the
client, so `huginn_investigate` waits at most 50 seconds; a drill-down that runs longer carries on,
and asking again within 10 minutes collects it.

The same panel prints everything needed to set it up by hand, for a different agent or when the
button will not do: the Claude Code one-liner, and for any other MCP client the command, the
`--mcp` argument and the server as configuration, which is the shape nearly every MCP client takes.
A client that starts Huginn itself this way loses it on every update, so reconnect it afterwards.

```json
{
  "mcpServers": {
    "huginn": {
      "command": "C:\\Users\\you\\AppData\\Local\\Huginn\\current\\Huginn.exe",
      "args": ["--mcp"]
    }
  }
}
```

The tools:

| Tool | Answers |
|---|---|
| `huginn_status` | Everything needing attention right now. Start here. |
| `huginn_crashes` | Sentry issues, most people reached in the last 14 days first, or over all time. |
| `huginn_services` | Application Insights findings, most severe first. |
| `huginn_investigate` | Why one finding is happening, over the window Huginn measured. |
| `huginn_usage` | The numbers behind the strip and the chart, as JSON, for statistics. |
| `huginn_pull_requests` | The review queues. |
| `huginn_builds` | Failing and retrying builds. |
| `huginn_refresh` | Asks a running Huginn to poll now, and waits for the result. |

Every answer opens with how old the snapshot is, and says so plainly once it is stale, because an
empty list from a source that stopped answering looks exactly like nothing being wrong.

Reading needs no credentials of the agent's own. The HTTP address listens on this machine only and
answers only a caller presenting the token, since any program on the machine can reach a local
port. It is served by the running app, so with Huginn closed Claude Code finds nothing there.
`--mcp` instead reads the file the running app wrote, and exits when the agent disconnects.
`huginn_refresh` and `huginn_investigate` are the two that talk back, by leaving a request the
running app picks up. If Huginn is not running, they say so rather than pretending.

Set `HUGINN_PROFILE` to keep a second install's settings, credentials and snapshot separate from
the first. Each profile also gets an HTTP port of its own, so a second copy can run beside the
first.

## Keeping internal names out

This repository is public, so nothing in it may name a customer, an employer or their
infrastructure. Two checks enforce that rather than leaving it to care.

Enable the hooks once per clone:

```bash
git config core.hooksPath .githooks
```

They refuse a commit whose **added lines or message** name a protected term, an email address
or something shaped like a credential. Removals are ignored, so taking a leaked term back out
is never blocked.

The list of real names lives in `.git/leak-terms.txt`, which is inside `.git` and so is never
committed; `.githooks/leak-terms.example.txt` documents the format. A deny-list naming the
things you are keeping out of a public history must not itself be published.

`.github/workflows/leak-scan.yml` runs the same script over every pushed commit, because a
local hook is one `--no-verify` away from doing nothing. Give the repository a `LEAK_TERMS`
secret to apply the literal list there too; without it the built-in shapes still apply.

## License

[MIT](LICENSE)
