<p align="center"><img src="docs/banner.svg" alt="Race Engineer: a voice race engineer and driving coach for iRacing" width="100%"></p>

**Race Engineer** is a voice on your radio while you drive in iRacing. It watches your telemetry, tells you
where you are losing time corner by corner, answers questions, sets up your pit stop and explains crashes.
You just talk. No push-to-talk, no screen, no overlay. It works in VR.

Every word is written live by [Claude](https://claude.com/claude-code) from your real numbers. There are no
canned phrases.

<p align="center"><img src="docs/radio.svg" alt="Example radio traffic during a lap" width="100%"></p>

## What it does

| | |
|---|---|
| 🎯 **Coaches every corner** | Compares each pass with your best clean lap: brake point, minimum speed, gear, throttle, coasting. Says the fix before the corner on the next lap, and what went wrong right after it. |
| 👍 **Tells you what worked** | When you beat your reference or fix a corner, it says exactly what you did so you can repeat it. |
| 🗺️ **Learns the track for you** | Builds the corner map from your first clean lap, or from an `.ibt` you already recorded. Guide mode talks you round a track you do not know. |
| 🏁 **Tracks rivals** | Times every car in your class, keeps the fastest rival lap between sessions, and compares it with you per corner. |
| 💥 **Explains crashes** | Records where every car was. Ask "what was that?" and it tells you who missed their braking and who hit whom. |
| ⛽ **Runs the pit wall** | Fuel to the end, laps left, and pit service by voice with a read-back: "forty litres and four tyres". |
| 🔧 **Listens to you** | "Quiet in turn one", "focus on turn seven", "shorter", "quiet for ten minutes". It remembers. |
| 📓 **Keeps a notebook** | It writes down what it learns about you and each track, and reads it back next session: your habits, your markers, what fixed which corner, how the last race went. |
| 🌐 **Is a full Claude** | It can search the web, read any iRacing variable, look at your setup, and give a debrief at the flag. |

It speaks the language you speak to it. English and Ukrainian are set up out of the box; add a voice for
another language in `config.json`.

## How it works

<p align="center"><img src="docs/how-it-works.svg" alt="Architecture: microphone and telemetry in, two Claude sessions, voice out" width="100%"></p>

Code does the maths and the timing. Claude only writes the words. A cue is released so that it ends before
your braking point, and never while you are braking, cornering, off track, in traffic or under yellow.

## What you need

- Windows 10 or 11 with **iRacing**
- **Claude Code** with a Claude subscription (the coach runs two Claude Code sessions on your login). The
  app checks for it and installs it for you if it is missing.
- An **ElevenLabs** API key (speech-to-text and text-to-speech)
- A microphone and headphones (a VR headset works as both)

Nothing else. Python and .NET are inside the app.

## Setup

1. Download `RaceEngineer-win-x64` from the latest [build](../../actions/workflows/build.yml) or
   [release](../../releases), unzip it anywhere and run `RaceEngineer.exe`.
2. **Claude Code**: if the check is red, press *Install*, then *Sign in*.
3. **ElevenLabs API key**: paste the key and press *Save*. A restricted key with *Text to Speech*,
   *Speech to Text* and *Voices: read* is enough.
4. When both checks are green, press **Start coach**.

The same window holds the few settings worth a click: language, how much it talks, microphone and
headphones, always listening or push to talk (with any button on your wheel), and whether pit commands are
sent to the sim. Everything else you say to the engineer.

Then start iRacing. The engineer greets you when it is on the radio and picks up your name, car and track
from the sim. Drive one clean lap (no off-track, no pit lane): that lap becomes your reference and the
coaching starts. Nothing about any track or car ships with the code. It measures every track from your own
laps.

To check sound before you drive, press *Radio check* in the app.

## Things to say

| You say | What happens |
|---|---|
| "How was that corner?" | Your last pass against your best: where the time went and the fix |
| "Where am I losing time?" | The worst corners of the last lap |
| "First time here, talk me round" | Guide mode: a cue before every corner |
| "Focus on turn seven" / "Quiet in turn one" | More detail there / nothing there |
| "This corner is called Rivazza" | It uses your name for the corner from now on |
| "My marker here is the 100 board" | Your own landmark goes into the cues |
| "How much fuel to the end?" | Laps left, laps of fuel, litres to add |
| "Forty litres and four tyres" | Sets the pit service and reads it back |
| "Who is fastest? What is the gap ahead?" | Standings, lap times, gaps |
| "What was that? Who hit me?" | A reconstruction of the crash |
| "What is the track temperature?" | Reads it from the sim |
| "Quiet for ten minutes" / "No more tips" | Silence; it still answers questions |
| "Shut down" | The bridge exits |

## Settings

The app writes your choices to `Documents\RaceEngineer\config.json`. You can edit that file by hand too:
only the keys you want to change. It overrides the defaults in `config.json` and survives updates.

| Key | Default | Meaning |
|---|---|---|
| `language` | `"en"` | Language it starts in and returns to |
| `voices` | en, uk | ElevenLabs voice id per language |
| `stt_language` | `""` | Pin speech recognition to one language. Empty means auto-detect |
| `talk_mode` | `"open"` | `"open"` listens all the time, `"ptt"` only while the push-to-talk button is held |
| `ptt_device` / `ptt_guid` / `ptt_button` | none | The push-to-talk button. Assign it in the app |
| `input_device` / `output_device` | `null` | Part of a device name. `null` is the Windows default |
| `pit_dry_run` | `true` | Pit commands are spoken but not sent. Set `false` to send them to the sim |
| `proactive` | `true` | Cues without being asked |
| `after_corner` | `true` | Remarks right after a corner |
| `max_cues_per_lap` | `3` | Limit for cues before corners |
| `min_loss_s` | `0.12` | Time lost in a corner before it is worth a cue |
| `barge_in` | `false` | Your voice interrupts the engineer. Use only with closed headphones |
| `radio_model` / `writer_model` | `"sonnet"` | Claude model for each session |

## Where things live

```
app/           the window: a native WinUI 3 app (C#). Checks, Start / Stop, settings.
bridge/        the coach: telemetry, lap maths, voice, Claude sessions (Python)
engineer/      RADIO.md and WRITER.md, the two prompts. Edit them to change how it talks.
tests/         offline checks that run on .ibt files, and live checks against the sim
build.ps1      builds everything into dist\RaceEngineer
```

The window starts the coach as a separate process and reads its log, so the two never take each other down.

## Build it yourself

You need Python 3.12+ and the .NET 9 SDK.

```powershell
git clone https://github.com/kozachenko-m/race-engineer.git
```

```powershell
.uild.ps1
```

The app lands in `dist\RaceEngineer`. GitHub Actions runs the same script on every push
(`.github/workflows/build.yml`) and keeps the folder as an artifact.

To work on the coach without building, `.\start.ps1` runs it straight from the source with a console.
`.\start.ps1 --text` runs without audio so you can type phrases, `--devices` lists audio devices, `--listen`
prints what the microphone hears. `dotnet run --project app` opens the window against the source checkout.

Everything about you and your driving stays on your PC in `Documents\RaceEngineer`:

```
.env                 your ElevenLabs key
config.json          your settings
engineer/prefs.md    how you asked the engineer to behave
engineer/driver.md   the engineer's own notes about you as a driver
engineer/tracks/     per car and track: the engineer's notes (.md), the measured corner map (.json),
                     your reference lap and the fastest rival lap (.npz)
logs/bridge.log      what it heard, what it said, how long it took
```

The engineer reads and writes this folder itself. The notes are plain Markdown, so you can read and edit
them. Delete the files of a track to make it learn that track again. Set `RACE_ENGINEER_HOME` to keep the
folder somewhere else.

## Safety and fair play

- It uses only the **official iRacing SDK**: it reads telemetry and sends pit service commands, which is
  what the SDK is for. It never touches steering, pedals, force feedback or the sim's memory.
- It is not a spotter. It does not call "car left".
- The crash reconstruction uses track position and speed only. There is no sideways position and no contact
  flag in the data, so side-by-side contact is a best guess and it says so.
- The Radio session can run commands and edit files on your PC without asking, because you cannot click
  while driving. Its prompt forbids touching the sim's inputs, deleting files or installing software. Read
  `engineer/RADIO.md` before you trust it, and narrow the tool list in `bridge/coach.py` if you want less.
- Rival laps and crash traces contain other drivers' names. They stay on your PC.

## Costs

Claude runs on your subscription. ElevenLabs bills speech in both directions: the microphone is transcribed
the whole time the bridge runs, and every spoken sentence uses characters. A long race evening can use a
noticeable part of a small monthly plan, so watch your usage for the first few sessions.

## Troubleshooting

| Problem | Try |
|---|---|
| No greeting at start | Press *Radio check* in the app, then check the *Headphones* setting |
| It does not hear you | Check the *Microphone* setting, then `logs\bridge.log` in the data folder (mic level is logged every 30 s) |
| Your language is recognised as another one | Set `stt_language`, for example `"en"` |
| No coaching yet | It needs one clean lap for the reference. Ask "do you have a reference lap?" |
| Pit commands do nothing | `pit_dry_run` is `true` by default |
| Answers are slow | Look for `turn` times in the log. The first answer after start is the slowest |

## License

[MIT](LICENSE). Not affiliated with iRacing, Anthropic or ElevenLabs.
