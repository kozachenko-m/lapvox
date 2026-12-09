<p align="center"><img src="docs/banner.svg" alt="LapVox: a voice race engineer and driving coach for iRacing" width="100%"></p>

**LapVox is a voice on your radio while you drive in iRacing.** It watches your laps, tells you
where you are losing time, answers your questions and sets up your pit stops. You just talk to it. There
is nothing to look at and nothing to press, so it works in VR.

<p align="center">
  <a href="https://github.com/kozachenko-m/lapvox/releases/latest/download/LapVox-Setup.msi"><img src="docs/download.svg" alt="Download for Windows" width="400"></a>
</p>

<p align="center"><img src="docs/app.png" alt="The LapVox window: two green checks and a Start coach button" width="820"></p>

## Get started

<p align="center"><img src="docs/steps.svg" alt="Download and install, get two green ticks, start the coach and drive" width="100%"></p>

1. **[Download the installer](https://github.com/kozachenko-m/lapvox/releases/latest/download/LapVox-Setup.msi)**,
   run it and press *Next*, *Install*, *Finish*. LapVox opens, and it is in your Start menu from now on.
   If Windows shows "Windows protected your PC", click *More info*, then *Run anyway*.
2. **Get two green ticks** in the window:
   - **Claude Code**: press *Install* if it asks, then *Sign in* with your Claude account.
   - **ElevenLabs API key**: [create a key](https://elevenlabs.io/app/settings/api-keys), paste it and
     press *Save*.
3. Press **Start coach**, open iRacing and drive. After one clean lap the coaching begins.

To test the sound before you drive, press *Radio check*.

## What you need

- Windows 10 or 11 with iRacing
- A paid [Claude](https://claude.com/pricing) subscription. It is the brain of the engineer.
- An [ElevenLabs](https://elevenlabs.io) account. It is the ears and the voice.
- A microphone and headphones. A VR headset works as both.

The app is free and open source. You pay only for those two accounts. Speech is billed by ElevenLabs as
you use it, so keep an eye on your usage for the first few evenings.

## What it sounds like

<p align="center"><img src="docs/radio.svg" alt="Example radio traffic during a lap" width="100%"></p>

## What it does

- 🎯 **Coaches every corner.** It compares each corner with your own best lap and tells you the fix before
  you get there again.
- 👍 **Tells you what worked**, so you can repeat it.
- 🗺️ **Learns any track from your laps.** On a new track, say "talk me round" and it calls every corner.
- ⛽ **Runs your pit stops.** "Forty litres and four tyres", and it is set.
- 🏁 **Watches your rivals**: gaps, lap times and where they are faster than you.
- 💥 **Explains crashes.** Ask "what was that?" and it tells you who hit whom.
- 📓 **Remembers you.** It keeps notes on your habits and every track, and picks up where you left off.

It answers in the language you speak. English and Ukrainian work out of the box.

## Things to say

| You say | What happens |
|---|---|
| "Where am I losing time?" | The worst corners of your last lap and how to fix them |
| "First time here, talk me round" | A cue before every corner |
| "Focus on turn seven" / "Quiet in turn one" | More help there / silence there |
| "How much fuel to the end?" | Laps left, fuel left, litres to add |
| "What is the gap ahead?" | Standings, lap times, gaps |
| "Quiet for ten minutes" | Silence. It still answers questions |

## If something is wrong

| Problem | Try |
|---|---|
| You hear nothing | Press *Radio check*, then pick your headset under *Headphones* |
| It does not hear you | Pick your microphone under *Microphone* |
| No coaching yet | It needs one clean lap first: no off-tracks, no pit lane |
| Pit commands do nothing | Turn on *Send pit commands to iRacing* |
| The first answer is slow | That is normal. The next ones are faster |

Still stuck? [Open an issue](https://github.com/kozachenko-m/lapvox/issues) and describe what
happened.

## Safe and fair

- It uses only the official iRacing SDK. It reads telemetry and sets pit service, nothing else. It never
  touches your steering, pedals or the sim's memory.
- It is a coach, not a spotter. It does not call "car left".
- Your laps, notes and settings stay on your PC in `Documents\LapVox`.
- The engineer runs as Claude Code on your PC and can run commands there.
  [What it is allowed to do](docs/DEVELOPING.md#what-the-engineer-is-allowed-to-do).

## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by
[SignPath Foundation](https://signpath.org).

- Committers, reviewers and approvers: [kozachenko-m](https://github.com/kozachenko-m)
- Every installer is built by [GitHub Actions](.github/workflows/build.yml) from the source in this
  repository.
- Privacy: this program will not transfer any information to other networked systems unless specifically
  requested by the user or the person installing or operating it. It sends your speech to ElevenLabs and
  your questions to Claude through the accounts you connect, and nothing anywhere else.

## For developers

How it works, building from source and every setting: [docs/DEVELOPING.md](docs/DEVELOPING.md).

[MIT](LICENSE). Not affiliated with iRacing, Anthropic or ElevenLabs.
