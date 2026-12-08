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

- Windows with **iRacing**
- **Python 3.12** or newer
- A **Claude** subscription (the bridge runs two Claude Code sessions on your login)
- An **ElevenLabs** API key (speech-to-text and text-to-speech)
- A microphone and headphones (a VR headset works as both)

## Setup

```powershell
git clone https://github.com/kozachenko-m/race-engineer.git
cd race-engineer
.\start.ps1
```

That is all. On the first run `start.ps1` sets the PC up by itself:

1. creates a Python environment and installs the packages,
2. opens the Claude login in your browser,
3. asks for your ElevenLabs API key once. A restricted key with *Text to Speech*, *Speech to Text* and
   *Voices: read* is enough.

Then start iRacing. The engineer greets you when it is on the radio and picks up your name, car and track
from the sim. Drive one clean lap (no off-track, no pit lane): that lap becomes your reference and the
coaching starts. Nothing about any track or car ships with the code. It measures every track from your own
laps.

To check sound before you drive: `.\start.ps1 --say "Radio check"` and `.\start.ps1 --listen`.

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

Defaults live in `config.json`. Put your own values in `Documents\RaceEngineer\config.json`: only the
keys you want to change. It overrides the defaults and survives updates of the code.

| Key | Default | Meaning |
|---|---|---|
| `language` | `"en"` | Language it starts in and returns to |
| `voices` | en, uk | ElevenLabs voice id per language |
| `stt_language` | `""` | Pin speech recognition to one language. Empty means auto-detect |
| `input_device` / `output_device` | `null` | Part of a device name from `.\start.ps1 --devices`. `null` is the Windows default |
| `pit_dry_run` | `true` | Pit commands are spoken but not sent. Set `false` to send them to the sim |
| `proactive` | `true` | Cues without being asked |
| `after_corner` | `true` | Remarks right after a corner |
| `max_cues_per_lap` | `3` | Limit for cues before corners |
| `min_loss_s` | `0.12` | Time lost in a corner before it is worth a cue |
| `barge_in` | `false` | Your voice interrupts the engineer. Use only with closed headphones |
| `radio_model` / `writer_model` | `"sonnet"` | Claude model for each session |

Other modes: `.\start.ps1 --text` runs without audio so you can type phrases, and `.\start.ps1 --devices`
lists audio devices.

## Where things live

The code folder holds only code and the two prompts:

```
bridge/        the Python bridge: telemetry, lap maths, voice, Claude sessions
engineer/      RADIO.md and WRITER.md, the two prompts. Edit them to change how it talks.
tests/         offline checks that run on .ibt files, and live checks against the sim
```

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
| No greeting at start | `.\start.ps1 --say "test"`, then check `output_device` |
| It does not hear you | `.\start.ps1 --listen`, then check `input_device` and `logs\bridge.log` in the data folder (mic level is logged every 30 s) |
| Your language is recognised as another one | Set `stt_language`, for example `"en"` |
| No coaching yet | It needs one clean lap for the reference. Ask "do you have a reference lap?" |
| Pit commands do nothing | `pit_dry_run` is `true` by default |
| Answers are slow | Look for `turn` times in the log. The first answer after start is the slowest |

## License

[MIT](LICENSE). Not affiliated with iRacing, Anthropic or ElevenLabs.
