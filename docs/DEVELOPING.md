# For developers

Everything here is for people who want to build the app or change how it works. To just use it, the
[README](../README.md) is all you need.

## How it works

<p align="center"><img src="how-it-works.svg" alt="Architecture: microphone and telemetry in, two Claude sessions, voice out" width="100%"></p>

Code does the maths and the timing. Claude only writes the words. A cue is released so that it ends before
your braking point, and never while you are braking, cornering, off track, in traffic or under yellow.

## Where things live

```
app/           the window: a native WinUI 3 app (C#). Checks, Start / Stop, settings.
engine/        the coach: telemetry, lap maths, voice, agent sessions (C#, no UI)
cli/           a console for the same engine: text mode, replays of recorded sessions, checks
engineer/      RADIO.md and WRITER.md, the two prompts. Edit them to change how it talks.
build.ps1      builds everything into dist\LapVox
```

The coach runs inside the window's process, on its own threads. It has three seams, so that parts can be
swapped without touching the rest:

- `engine/Agents/` - the agent behind the engineer. `IAgentBackend` opens a long-lived session and streams
  its answer; `ClaudeCode.cs` drives the Claude Code CLI. Another CLI (Codex, OpenCode, ...) is one more file.
- `engine/Tools/` - what the engineer can do in the car. The tools are served to the agent as a local MCP
  server, so any agent that speaks MCP gets them.
- `engine/Sim/` - where telemetry comes from. `ISimFeed` is iRacing live, or a recorded `.ibt` played back.

## Build it yourself

You need the .NET 11 SDK.

```powershell
git clone https://github.com/kozachenko-m/lapvox.git
```

```powershell
.\build.ps1
```

The app lands in `dist\LapVox`. GitHub Actions runs the same script on every push
(`.github/workflows/build.yml`), and every push to `main` becomes a release with the installer (`LapVox-Setup.msi`) attached.

`dotnet run --project app` opens the window from the source checkout. To work on the coach without the
window, `dotnet run --project cli -- <command>` runs the same engine in a console:

| Command | What it does |
|---|---|
| `text` | No audio: type phrases, read the answers |
| `text <file.ibt> [skip_s]` | The same, while a recorded session plays as if the sim were running |
| `run` | The full coach with microphone and voice |
| `replay <file.ibt>` | Feeds a recording through the telemetry pipeline and prints every corner and lap |
| `offline <file.ibt>` | The lap maths on a recording, as JSON lines |
| `say "..."`, `listen`, `probe`, `capture-button` | Voice, microphone, setup and wheel-button checks |

## The data folder

Everything about the driver stays on their PC in `Documents\LapVox`:

```
.env                 the ElevenLabs key
config.json          settings
engineer/prefs.md    how the driver asked the engineer to behave
engineer/driver.md   the engineer's own notes about the driver
engineer/tracks/     per car and track: the engineer's notes (.md), the measured corner map (.json),
                     the reference lap and the fastest rival lap (.npz)
logs/bridge.log      what it heard, what it said, how long it took
```

The engineer reads and writes this folder itself. The notes are plain Markdown, so you can read and edit
them. Delete the files of a track to make it learn that track again. Set `LAPVOX_HOME` to keep the
folder somewhere else.

## Settings file

The app writes your choices to `Documents\LapVox\config.json`. You can edit that file by hand too:
only the keys you want to change. It overrides the defaults in `config.json` and survives updates.

| Key | Default | Meaning |
|---|---|---|
| `language` | `"en"` | Language it starts in and returns to |
| `voices` | en, uk | ElevenLabs voice id per language |
| `stt_language` | `""` | Pin speech recognition to one language. Empty means auto-detect |
| `talk_mode` | `"open"` | `"open"` listens all the time, `"ptt"` only while the push-to-talk button is held |
| `stt_gate` | `true` | Send the microphone to ElevenLabs only while somebody speaks: a local voice detector (Silero VAD) with an open microphone, the button with push to talk. `false` streams all the time, silence included, and every second of it is billed |
| `stt_gate_speech` | `0.5` | How sure the detector has to be that it hears a voice, 0 to 1. Raise it if noise opens the link, lower it if quiet speech is missed. The log prints the highest value of the last 30 s as `speech` |
| `stt_gate_hold_secs` | `2.0` | How long after the last word the link stays open |
| `ptt_device` / `ptt_guid` / `ptt_button` | none | The push-to-talk button. Assign it in the app |
| `input_device` / `output_device` | `null` | Part of a device name. `null` is the Windows default |
| `pit_dry_run` | `true` | Pit commands are spoken but not sent. Set `false` to send them to the sim |
| `proactive` | `true` | Cues without being asked |
| `after_corner` | `true` | Remarks right after a corner |
| `max_cues_per_lap` | `3` | Limit for cues before corners |
| `min_loss_s` | `0.12` | Time lost in a corner before it is worth a cue |
| `barge_in` | `false` | Your voice interrupts the engineer. Use only with closed headphones |
| `radio_model` / `writer_model` | `"sonnet"` | Claude model for each session |

## What the engineer is allowed to do

The Radio session can run commands and edit files on the PC without asking, because the driver cannot
click while driving. Its prompt forbids touching the sim's inputs, deleting files or installing software.
Read `engineer/RADIO.md` before you trust it, and narrow the tool list in `engine/Coach.cs` if you want
less.

The crash reconstruction uses track position and speed only. There is no sideways position and no contact
flag in the data, so side-by-side contact is a best guess and it says so.

## Signing the installer

Windows warns about an installer nobody has signed. The workflow can have it signed for free by
[SignPath Foundation](https://signpath.org), which signs open source projects. Until this is set up the
signing step is skipped and the release carries the unsigned installer.

1. The repository must be public, with a release that already has `LapVox-Setup.msi` in it, and every
   maintainer needs two-factor sign-in on GitHub.
2. Apply at <https://signpath.org/apply>. They check the project against their
   [terms](https://signpath.org/terms) and create a SignPath organization for it.
3. In SignPath: add the trusted build system *GitHub.com* and link it to the project, install the SignPath
   GitHub App on this repository, and give the project this artifact configuration (the workflow sends the
   installer inside a zip):

   ```xml
   <artifact-configuration xmlns="http://signpath.io/artifact-configuration/v1">
     <zip-file>
       <msi-file path="LapVox-Setup.msi">
         <authenticode-sign/>
       </msi-file>
     </zip-file>
   </artifact-configuration>
   ```

4. In the GitHub repository settings, under *Secrets and variables → Actions*, add the secret
   `SIGNPATH_API_TOKEN` (a SignPath user that may submit signing requests) and the variable
   `SIGNPATH_ORGANIZATION_ID`. If the project or signing policy is not called `lapvox` and
   `release-signing`, also set `SIGNPATH_PROJECT_SLUG` and `SIGNPATH_SIGNING_POLICY_SLUG`.

From then on every push to `main` waits up to 20 minutes for somebody to approve the signing request on
signpath.io, and the release gets the signed installer.
