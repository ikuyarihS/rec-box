# RecBox

Record your microphone and your PC's sound with one button. Stop, and you get a folder of clean WAV files plus a
`session.json` that explains them, ready to hand to an LLM or a transcription tool later. Optional: a free, offline
Whisper transcript after each recording, and a live coach (off by default) that reads the live text and tells you
what to say, which of your questions got answered and what was agreed.

The interface is in English or Vietnamese (Tiếng Việt). It follows the Windows display language the first time
(a `vi-*` language gives Vietnamese); the **English / Tiếng Việt** buttons in the title bar switch it at once, with no
restart, and RecBox remembers the choice (also under Settings, Interface). The coach's own output language is a
separate setting.

New in 1.3.6: a cleaner main page. The record button sits beside its state, timer and hint, so the top of the window
shows what is happening at a glance. The choices are in two groups, Sound (microphone, system audio, spoken language)
and Text and coach (transcript, live text, coach, translation). The spoken language list opens with Change and closes
with Done; the languages picked and what Auto found stay in view.
See the Changelog for details.

## Use it

1. Install: run `RecBox-win-Setup.exe`. It installs for the current user only (no admin prompt) and opens RecBox.
2. Press the big red button, or **Space**. Press it again to stop.
3. Click **Open** to see the files, or the copy button to copy the folder path.

Pick what to record under **Sound** on the main page:

| Source | What it records | Device list |
|---|---|---|
| Microphone | your voice | any input; "Default" follows Windows and switches automatically when Windows switches |
| System audio | everything the PC plays: the other side of a Teams/Meet/Zoom call, videos | any output; same "Default" option |

Turn either one off with its switch. The level bars show what is coming in while you record. If the mic stays near
silence for about 5 seconds, RecBox warns "Mic is very quiet".

While recording, RecBox unmutes the microphone it captures and raises its Windows volume to 100% and its hardware
"Microphone Boost" (when the device has one) to the maximum. Everything goes back when the recording stops, when it
moves to another device, and when RecBox closes; after a crash, at the next start, or for a mic that is unplugged or not ready then, at the first start it can be reached. Each change is in the log. Turn it
off with **Boost mic to maximum while recording** in Settings.

If you plug in a headset or Windows changes the default device mid-recording, RecBox keeps recording on the new
device (when the device is set to "Default"). If a device is unplugged, it reopens it or falls back to the
default. Each switch is listed in `session.json`.

## What you get

One folder per recording, named by start time, under `Documents\RecBox` (change it in Settings):

```
2026-11-03_14-05-22/
  mic.opus           your microphone, raw, full quality: 48 kHz mono Opus, about 28 MB per hour (mic.flac when lossless)
  mic_16k.wav        same, cleaned up, 16 kHz mono WAV: the transcript's input, removed once it is done (unless kept)
  speaker.opus       system audio, raw, full quality, 48 kHz mono Opus (speaker.flac when lossless)
  speaker_16k.wav    same, 16 kHz mono WAV, like mic_16k.wav
  mixed.opus         both together, raw, 48 kHz mono Opus (when both sources are on; mixed.flac when lossless)
  mixed_16k.wav      both together, cleaned up, 16 kHz mono WAV (only with Keep speech copies)
  session.json       start and end times, length, devices, device switches, what each file is, what was processed
  transcript.md      only with transcription on: "[00:42] You: ..." / "[00:45] Others: ..."
  transcript.srt     same transcript as subtitles
  transcript.vi.md   only with "Translate to" set to a language other than English: each line translated, the original under it
  coach.md           only with the live coach on: cues, your questions with answers, next steps, notes
  coach.json         same coach notes with seconds, plus the AI used, calls and tokens
  slides/            only with "Save slides" on: slide-hh-mm-ss.png each time the meeting window shows a new slide
```

All tracks start at the same moment and have the same length, so time 00:42 is the same instant in every file.
Silence is kept as silence (system audio sends nothing while nothing plays; RecBox fills those gaps).
The mixed track can be turned off in Settings.

**Audio files** (Settings, Files): the full-quality tracks are mono, because voices are mono and stereo only doubled
the bytes. By default they are Opus at 64 kbps, 48 kHz, which keeps speech as it was recorded (on a real meeting the
level of every 20 ms of speech stayed within 0.1 dB on average). **Lossless audio files (FLAC)** keeps every sample
instead (mono FLAC at the capture rate), 3 to 5 times the size of Opus. Media Player on Windows 11 plays `.opus` and
`.flac` (Windows 10 may need the free Web Media Extensions from the Microsoft Store), and so do VLC and Audacity. The
encoders are part of RecBox (Concentus for Opus, RecBox's own FLAC writer; files are read back with NAudio.Flac):
nothing to install.

**Keep speech copies (16 kHz mono)** (Settings, off by default): `mic_16k.wav` and `speaker_16k.wav` are the
transcript's input. They are made at Stop exactly as in 1.3.7 (byte for byte), so the transcript does not change, and
removed once the transcript is done (`session.json` then no longer lists them). Turn the setting on to keep them and
`mixed_16k.wav` for other speech-to-text tools or an LLM. With the transcript off and the setting off, none is written;
a transcript made later decodes the Opus or FLAC tracks.

Measured on a copy of a 39 min 27 s meeting (2026-12-16, 2366.775 s): its 1.3.7 `mic.wav` and `speaker.wav` encoded
the way 1.3.8 does at Stop, MB (10^6 bytes) per hour of recording:

| File | 1.3.7 (WAV) | 1.3.8 Opus (default) | 1.3.8 FLAC (lossless) |
|---|---|---|---|
| mic | 691.20 (`mic.wav`) | 28.07 (`mic.opus`) | 86.17 (`mic.flac`) |
| speaker | 691.20 (`speaker.wav`) | 27.77 (`speaker.opus`) | 104.89 (`speaker.flac`) |
| mixed | 691.20 (`mixed.wav`) | 29.16 (`mixed.opus`) | 131.70 (`mixed.flac`) |
| mic_16k.wav, speaker_16k.wav | 115.20 each | 115.20 each, until the transcript is done | same |
| mixed_16k.wav | 115.20 | only with Keep speech copies | same |
| Total, transcript done | 2419.20 | 85.00 (96 % less) | 322.76 (87 % less) |
| Total while the transcript runs | 2419.20 | 315.40 | 553.16 |

Saving this 39-minute meeting took 68 s with Opus and 34 s with FLAC, against 35 s in 1.3.7, on the same laptop
under the same load: the encoding runs at Stop.

**Clean up speech copies** (Settings, on by default) applies to `mic_16k.wav` and `mixed_16k.wav`: an 80 Hz high-pass
for hum, then one fixed gain that brings the peak to -1 dBFS. The gain is between 0 and +12 dB, so a file is never turned
down and never raised by more than 12 dB, and it never clips. `mixed_16k.wav` sums the mic and the system audio, each
filtered and raised this way, then runs a limiter at -1 dBFS. `speechProcessing` in `session.json` lists the gain each
file got. A completely silent file, or one that could not be processed, keeps the plain copy and says so there.

## Transcription (optional, off by default)

Settings, Transcription, turn on "Transcribe after each recording", pick a model, press **Download** once.
After every recording RecBox writes `transcript.md` and `transcript.srt`. Your voice is labelled **You**,
system audio **Others**.

**Translate to** (Settings holds the default; the main screen changes it for one recording): Off, English,
Vietnamese, Japanese, Chinese, Korean, French, German or Spanish.

- English is Whisper's own translate, on this PC and offline, as before.
- Any other language goes as text through the AI tool picked for the coach (see "Pick the AI" below), also while
  the coach is off. Live lines show the original with the translation under it; after Stop RecBox writes
  `transcript.<lang>.md` (for example `transcript.vi.md`) beside `transcript.md`, and `session.json` gets a
  `translation` entry (language, AI, lines, tokens). The live text files keep both texts. Translation runs in the
  background and backs off like the coach (30 s, doubling up to 10 minutes): a slow or broken AI never holds up the
  recording, the live text or the save. Lines already in the target language are left as they are.
- With no AI tool set up, the main screen offers the tool picker right there. The privacy line names the tool
  the lines go through.

| Model | Download | Notes |
|---|---|---|
| Auto | - | default; picks the model below for this PC (see the table after this one) |
| Tiny | 31 MB | English only in practice; Auto uses it only when the language is set to English |
| Base | 60 MB | clear English speech; Auto uses it only for English |
| Small | 190 MB | the smallest model good enough for Vietnamese and other languages |
| Medium | 539 MB | more accurate than Small; live text on strong processors |
| Large v3 Turbo | 574 MB | most accurate; best with a graphics card |

### What to expect on your PC

**Auto** measures the PC each time: free and total RAM, the graphics card's own memory (DXGI), physical processor
cores and AVX2. It picks for the full transcript and for live text separately, and logs the pick and why
(`model choice: Auto picked Large v3 Turbo for the transcript: ...` in `recbox.log`).

| PC | Auto, full transcript | Auto, live text | Runs on | Speed |
|---|---|---|---|---|
| Separate graphics card with 1.8 GB or more of its own memory (RTX 3060 6 GB, GTX 860M 2 GB), 8 GB RAM | Large v3 Turbo | Large v3 Turbo | that card (Vulkan); processor if Vulkan fails | measured on an RTX 3060 Laptop (replay below): live text 3.4 s behind (median), 10 s (95 %), never skipped; transcript of an 18 min meeting in 6.9 min. A GTX 860M is not measured: it catches up by decoding queued speech together |
| No usable card, 8 or more cores and 16 GB RAM | Large v3 Turbo | Medium | processor | estimate: transcript slower than real time (after Stop); live text catches up when behind |
| No usable card (integrated graphics only), 4 or more cores, 8 GB RAM | Large v3 Turbo | Small | processor | measured as 3 threads of an i7-12800H (replay below): live text 52 s behind (median), 114 s (95 %), skipped 151 s once; transcript (Large v3 Turbo, 30 s windows) of an 18 min meeting in 34.6 min, 1.9 times its length, and a real 4-core laptop is slower |
| 4 GB RAM, or less than 1.5 GB free | Small | Small | processor | slow; Base when the language is English |
| Processor without AVX2 | Small | Small | processor (no-AVX build) | slow; Base when the language is English |

- The graphics card is the separate (discrete) card with the most memory of its own, picked from the Vulkan
  device list and logged (`Vulkan1 = NVIDIA GeForce RTX 3060 ...`): Vulkan lists a laptop's Intel graphics first,
  and RecBox 1.1 ran there by mistake. It is used only when it has room for the model plus 512 MB for Windows
  (Small 1.4 GB, Large v3 Turbo 1.8 GB, Medium 1.9 GB). Integrated graphics share system memory and are no faster
  than the processor, so they are never used. No Vulkan driver means the processor.
- Tiny and Base are never picked for Vietnamese or Auto language: they turned a Vietnamese meeting into noise.
- A graphics card attempt that fails, or that turns out slower than the processor with the same model, turns
  "Use the graphics card" off in Settings with the reason and the time, until the card passes a short test at the next
  start (see below). To compare, the transcript after the first one on the card runs once on the processor; after that
  the faster of the two is kept (a card that was slower has to beat the processor in that test).
- While you record with live text on the processor although a graphics card that fits is turned off, the main page says
  so. **Use the graphics card** there turns it on and moves live text to it; no speech is lost.
- Auto never uses a larger model than it picked for the PC. If its pick is not downloaded, a smaller downloaded
  model fills in down to Small (Settings says which); otherwise the pick is downloaded.
- The transcript after Stop runs below normal priority with one physical core left free, so the recording never
  waits for it. Live text runs at normal priority (1.3.3): below normal, a busy browser or screen share starved it.
- On the graphics card the transcript after Stop cuts speech like live text (Silero, pauses of 0.45 s, pieces of
  at most 8 s); on the processor it decodes windows of up to 30 s (4 times fewer passes).
- Rows marked estimate are not measured; Auto adapts to what it measures, and you can always pick a model yourself.

#### Measured: replay of a real meeting (2026-11-19, 18 min, Vietnamese, both sides)

`RecBox.exe --replay <copy of a recording folder> [--profile pc|cpu] [--no-post | --post-only]` plays `mic_16k.wav` and `speaker_16k.wav` into
live text at recording pace (no window, no audio device) and then runs the transcript, the same code as a
recording. Scored with the evaluation's `score.py` against a faster-whisper large-v3-turbo reference, per 60 s
window: syllable error rate (lower is better), next to the owner's live meeting kit (faster-whisper large-v3-turbo)
on the same meeting.

| Window (s) | Kit live | RecBox live (RTX 3060) | RecBox transcript (RTX 3060) | RecBox live (CPU, Small) | RecBox transcript (CPU, Turbo) | RecBox 1.1 live |
|---|---|---|---|---|---|---|
| 0-60 | 0.224 | 0.265 | 0.220 | 0.448 | 0.386 | 0.641 |
| 180-240 | 0.298 | 0.287 | 0.309 | no line (skipped) | 0.567 | 0.725 |
| 420-480 | 0.403 | 0.199 | 0.299 | 0.312 | 0.307 | 0.762 |
| 700-760 | 0.556 | 0.401 | 0.415 | 0.585 | 0.517 | 0.870 |
| 1000-1060 | 0.270 | 0.213 | 0.242 | no line (after Stop) | 0.332 | 0.720 |

CPU = the profile Auto sees on a 4-core laptop with 8 GB and no usable card, run as 3 threads of an i7-12800H.
The CPU transcript decodes 30 s windows; it is within 0.10 of the kit in 3 of 5 windows and above that in 0-60 and
180-240 (the same 30 s windows failed 2 windows on the RTX 3060 too, which is why the card decodes short pieces;
on the processor short pieces would take about 4 times longer). It took 2075.5 s for the 1084 s meeting.

Whole meeting: Vietnamese lines 97.1 % live and 97.9 % in the transcript on the RTX 3060, 98.6 % live and 99.0 %
in the transcript on the CPU (kit 96.9 %); stock phrases ("See you next time" and the like) 0 everywhere (1.1 live
text had 56, "See you next time!" 25 times); no line repeated more than 3 times (live at most 2, transcript 3, a
short line in 5 s of noise at 14:13); no repeated-word loops. Sources: `summary-pc.json` and `summary-cpu.json`
(fields `live_all`, `transcript_all`, `kit_all`) written by the replay's scoring script beside each replay copy;
the 1.1 counts are the same stock-phrase pattern applied to the evaluation's `live_lines.json` of the original
recording.

### Live text

Press **Live text** at the top of the main window (one click, also while recording). It opens a panel on the right
side of the same window (no extra window in Alt-Tab or the taskbar; RecBox remembers whether it was open and its
width). It shows what is said while you record: **You** (your mic) and **Others** (system audio), each line with
its time. It scrolls along with the newest line; scroll up to read back and it stops following until you go back
down (or press **Jump to latest**). **Copy all** copies the lines; **Translate to** applies to the next lines. The top line says how far behind the live text is (`Live`, `~3 s behind`).

- Live text is on when "Transcribe after each recording" is on, unless you turn it off (main screen or the panel).
  Turning it on downloads the models it needs once (and Silero, the speech detector, 0.9 MB).
- Spoken language: **Auto** listens to about the first minute of speech (the other side counts more than your
  mic), picks the language by a vote and keeps it for the recording; or click **Change** and check one (Vietnamese, English, ...), or
  **Vietnamese + English** (English only where Whisper is sure, p 0.8 or more). The screen says what was picked and
  why; a change applies from the next piece of speech, and the transcript after Stop uses the language at Stop.
  Both are saved in `session.json` and `live-transcript.json`.
- How it works: the captured audio is turned into 16 kHz mono and cut where people pause (Silero voice detection,
  the meeting kit's cut since 1.3.5: a pause of 0.45 s ends a piece, pieces of 2 to about 4 s; a piece that reaches
  4 s is cut at its latest pause that ends within its last 1 s, else at 4 s; loudness if Silero cannot run), and
  each piece goes to one live worker process
  (`RecBox.exe --live-worker`) that keeps the model loaded. If that process crashes it is started again (after 3
  crashes in a minute live text stops and says so).
- Every line goes through the same filters as the transcript: Whisper's tags (`[Music]`) and stock phrases
  ("subscribe to the channel") are dropped, unsure words are marked `[?]`, text in another script is dropped,
  repeats collapse, and a mic line that is the speakers heard by the mic is marked **You (echo?)** (kept).
- With a brief that says `Me: <your name>` and `Them: <their names>` (see Live coaching), live text writes those
  names instead of You and Others, and names from the brief that speech recognition splits or misspells ("Flow 3D")
  are written the brief's way ("Floor3D"). The same names go into `session.json` (`speakers`) at Stop, so the saved
  `live-transcript.txt` / `.json`, `transcript.md` / `.srt` and a later Transcribe again use them too.
- While live text runs, `live-kit.txt` in the recording folder gets one line per live line in the meeting kit's
  format, `[HH:MM:SS] [Remote]|[Me]|[Me?echo] text` (wall clock of the line's start), appended and flushed per
  line, never rewritten, so the kit's coaching monitor tails a RecBox recording unchanged. `session.json` lists it.
- Device changes and catch-ups appear as notes in the live text (and the coach sees them as RecBox notes).
- Falling behind never switches to a smaller model and never skips speech, at any lag: 8 s or more behind, the
  queued speech of one source is decoded together (up to 28 s at once, about the cost of one piece), and every
  queued piece is decoded later; the status line says how far behind it is. The recording itself is never slowed:
  live text only gets a copy of the audio.
- When you press Stop, `live-transcript.txt` and `live-transcript.json` (start and end seconds, source `mic`,
  `speaker` or `note`) are saved in the recording's folder. The full `transcript.md` still runs after Stop as
  before; it is the more accurate one.

It runs on this PC with [Whisper.net](https://github.com/sandrohanea/whisper.net) (whisper.cpp): free, offline,
nothing is uploaded. It uses the graphics card through Vulkan when it can and the processor otherwise; turn off
"Use the graphics card" if a graphics driver misbehaves.

Large v3 Turbo on the RTX 3060 (whisper.cpp's own log): 573 MB of weights plus about 450 MB of buffers per
decoder state. Small and Medium were not measured on a graphics card; check on the target machine.

Recording never depends on transcription: with no model, no graphics driver or a failed load, the recording is
saved as usual and `session.json` says why there is no transcript (`model-missing` or `failed` with the reason).
Transcription starts only after the files are saved.

Whisper runs in a separate worker process (`RecBox.exe --transcribe-worker ...`). If the speech engine crashes
(a processor without AVX/AVX2, a broken graphics driver, out of memory), only the worker ends: RecBox keeps
running and that transcript is `failed` in `session.json` with the worker's `exitCode` and a readable reason, for
example `the processor lacks an instruction the speech engine needs (AVX/AVX2) (worker exit code 0xC000001D)`.

- RecBox checks the processor first: with AVX, AVX2 and FMA it tries Vulkan (graphics card), then the normal CPU
  build; without them it uses only the no-AVX CPU build.
- If the graphics card attempt fails or crashes, RecBox retries once on the processor and turns "Use the graphics
  card" off in Settings (with the reason and the time), so the next transcripts go straight to the processor. At the
  next start the card decodes a 6 s clip in the background and is used again when that works. After 3 real failures
  within 14 days RecBox stays on the processor. Turn the switch on to try again at once; a switch you turned off
  yourself is never changed.
- A worker that Windows ends (restart, shutdown, sign-out; exit code `0x40010004`) or that ends while RecBox closes is
  no failure: the graphics card stays on, nothing is retried on the processor, and the transcript is `interrupted` in
  `session.json` and resumes at the next start from its last finished part.
- Before loading a model RecBox checks free memory (about twice the model file plus 300 MB) and refuses with a
  clear message instead of crashing.
- **Transcribe again** (the round arrow on the last recording's card) writes the transcript of that recording once
  more, for example after a model download or a language change.

## Live coaching (optional, off by default)

The coach reads the live text while you record and writes, in the **Coach** tab of the live text panel:

- **Say or ask now**: a short cue when you should act in the next minute (a question is put to you, one of your
  questions can be asked now, the meeting wraps up before it is answered, a figure contradicts your brief). At most
  one every 3 minutes; each one also appears as a quiet Windows notification (no sound, never takes focus).
- **Questions**: the questions from your brief, plus questions others ask, each with the answer heard so far.
- **Next steps** (what, who, when), **Needs your attention** (claims to check, device notes) and **Notes** (facts,
  numbers, objections, decisions). Numbers heard live are marked `[to confirm]`.

It needs Live text on. When you press Stop, the notes are saved as `coach.md` and `coach.json` (times from the
recording start) and `session.json` gets a `coach` entry (AI, calls, tokens, counts). A coach that fails or
answers slowly never slows the recording or the live text: it shows a short note ("Trying again in 30 s") and backs
off (30 s, doubling up to 10 minutes; a call that fails 3 times is dropped).

### Set up a meeting

Turn on **Live coach** on the main screen (or in the Coach tab), then **Set up this meeting**:

- **Goal** and **your role** in your own words.
- **Brief**: paste it or **Load a file** (text or Markdown). The coach reads it every time. Lines it understands:
  `Me: Lan` and `Them: Mr Sato, Ms Ito` (names for live text and the coach), `Hotwords: Floor3D, TripleA` (names
  and terms that wake the coach), and a `Questions to ask` heading with a bullet list (filled in as they get answered).
- **Style**: Balanced coach, Sales or partner meeting, Interview, Technical review or Notes only, plus your own
  instructions in free text.
- **The coach writes in**: the meeting's language or a fixed one.
- Goal, brief, role and style can be changed during the meeting; the coach uses them from its next look.
- **Save slides from the meeting window** (off by default, stays on this PC): give words of the window title (Meet,
  Zoom, Teams) and RecBox saves `slides/slide-hh-mm-ss.png` each time that window shows a new slide (a slide shown
  again or a dark video frame is skipped).

### Pick the AI

RecBox uses an AI tool installed on this PC, signed in with your own account. It never calls a cloud API with a
key and keeps no keys. The list marks which tools it found (`<NAME>_BIN`, PATH, `%USERPROFILE%\.local\bin` or the
npm folder `%AppData%\npm`; checked again every 10 s).

| AI tool | Setup | Where your text goes | How it runs |
|---|---|---|---|
| Claude Code (default) | install [Claude Code](https://claude.com/claude-code), sign in once | Anthropic | `claude -p --output-format json [--model <m>] --effort low --system-prompt-file <temp> --tools "" --setting-sources "" --strict-mcp-config --no-session-persistence`, the text on stdin |
| Codex CLI | install Codex, sign in once | OpenAI | `codex exec --json --skip-git-repo-check --sandbox read-only [--model <m>] -`, the prompt on stdin |
| Gemini CLI | install Gemini CLI, sign in once | Google | `gemini -p "<instruction>" --output-format json [-m <m>]`, the prompt on stdin |
| Local model server | address and model name: `http://localhost:11434/v1` for Ollama, `http://localhost:1234/v1` for LM Studio | nowhere: only `localhost` or `127.x` addresses are accepted | OpenAI-compatible chat request to that address |

Models: each tool's own default, or type any model the tool knows. For Claude Code the list offers **Sonnet 5.5**
(balanced), **Haiku 5.5** (fastest) and **Opus 5.5** (strongest). The Codex and Gemini command lines follow their
documentation; they were tested with stand-in programs, not with the real tools.

Every tool runs headless with no window, inside a Windows job object (the kept Claude Code session and its spare
too): Stop, pausing the coach, closing RecBox or RecBox being killed ends the tool and everything it started. The prompt file (`%TEMP%\recbox-coach-<pid>-<id>.md`)
is deleted after each call, and files left by an earlier run that crashed are removed at the next start. A request
to a local server is cancelled the same way.

Another AI or model picked during a recording is used from the coach's next look when it can be made; otherwise the
coach keeps its AI and says why. The privacy line always names the AI the running coach really uses. A coach that
could not start (tool not found, a wrong address) starts by itself once the cause is fixed (checked every 10 s).
There is no need to switch the coach off and on.

### Privacy

- The coach is off by default. While it is off, or when its AI runs on this PC (Ollama, LM Studio at a `localhost`
  or `127.x` address), the main screen says "On this PC, offline. Nothing leaves your computer."
- With a CLI tool the screen says instead which vendor gets what, for example "Audio stays on this PC; while the
  coach is on, the live text and your meeting brief are sent through Claude Code (Anthropic)." (or "Codex (OpenAI)",
  "Gemini CLI (Google)"). With Translate to a language other than English it names the lines to translate too
  (the live text and, after Stop, the transcript lines). English translation stays offline. Audio is never sent.
- RecBox keeps no API keys. The `coach-keys.dat` of the 1.3.0 preview is deleted at start; an old "Anthropic API"
  choice becomes Claude Code. **Copy diagnostics** removes the goal, brief, role, instructions, brief file and any
  key, token or password from the copied `settings.json`.

### Tokens

Each look sends a lean prompt: the coach rules, your brief (cut at 12,000 characters), what the coach already wrote
(the newest notes only), the last 3 minutes of live text (at most 6,000 characters) and the new lines (at most 5,000).
The prompt never grows with the meeting length. A free local filter decides when to look: fillers ("dạ", "yeah"),
repeats, junk lines and echo-only mic lines never wake it; lines said within 2.5 s go together; a question, a
number, an action word, a term from your brief, a topic change, or 6 quieter lines wake it. One call runs at a time.
Claude Code runs as one session kept open for the recording (1.3.5), with a second one started in the background as
a spare: a wake is one more turn of a running session, not a new start. A session that dies, is 30 minutes old or
has answered 10 wakes is swapped for the spare; a session that fails mid-answer sends that wake as one plain call.
A failed session is started again after a short wait (1 s, doubling up to 30 s), never given up for the rest of the
recording; only a wake with no session ready goes as one plain call. One wake has one time limit: a session turn may
take 30 s, and the plain call that answers it only what is left of the 90 s. Pausing the coach closes the session and the spare;
turning it on again starts them. Translation with Claude Code always uses plain calls and keeps no session.
After 300 calls in a recording it stops and says so. RecBox shows no prices: the Coach tab shows the running count
and the tokens in, out and cached, as each tool reports them, or counted as characters / 4 and marked "(estimate)"
when a tool reports none. Before you start, the setup shows an estimate of tokens per hour for the coach and for
translation.

The junk filter keeps lines in the meeting's languages: with a fixed language, that one plus English; with Auto,
Vietnamese, English and Japanese until the language is detected, then the detected one plus English.

Measured on the 18-minute meeting of 2026-11-19 (264 live lines, replayed through the coach with the rule-based
practice AI and the default languages, so no real calls): 86 looks, 5 cues shown (15 held back by the 3-minute
limit), prompts of about 1,800 tokens each (counted as characters / 4; Vietnamese text can count up to twice that),
so about 155,000 tokens in for that meeting. With a real AI each call takes a few seconds and lines said meanwhile
go into the next call, so real meetings make fewer calls than this replay.

Replay any saved recording yourself (no window, nothing sent with the default practice AI):

```powershell
RecBox.exe --coach-replay "<recording folder>" --out "<folder>" [--brief brief.md] [--goal "..."] [--languages vi,en]
           [--provider fake|claude|codex|gemini|openai] [--model claude-haiku-5-5] [--minutes 5] [--max-calls 20]
RecBox.exe --repair-wav "<recording folder or file>"   # fixes WAV headers a crash left unfinished
```

The coach replay ends with one report line: wakes, real model calls (session turns and plain calls, with how many
failed and how many wakes went as a plain call), the cue delay from the end of the speech that woke
the coach to the cue (median and 95 %), and the tokens. With `--provider fake` (the default) nothing is sent and
nothing is paid. A wake runs at its own time between lines (2.5 s after the last line, as in a recording); only the
AI call itself runs at real speed.

### RecBox and the meeting kit

What the LIVE-MEETING kit (scripts) can do, and where it is in RecBox 1.3.0:

| Kit capability | In RecBox |
|---|---|
| The kit's coach (its listener scripts): a free filter, lines said within 2.5 s go together, one Claude session kept warm | implemented: the live coach (1.3.5: one Claude Code session kept open, with a warm spare) |
| Reply lines LOG / QA / NEXT / CUE / ESCALATE / SKIP, markdown-wrapped tags read too | implemented (Coach tab, coach.md) |
| CUE at most once per 3 minutes, as a notification | implemented (quiet tray notification, no focus) |
| Number guard ([CẦN XÁC NHẬN]) | implemented as `[to confirm]` |
| Retry with backoff, stall timeout, failure note | implemented (90 s per call, 30 s to 10 min backoff, short note) |
| Context rotation (brief rebuilt from the lead + last 3 minutes) | implemented: every look sends the brief and the last 3 minutes; since 1.3.5 the kept Claude Code session also holds its earlier looks and is swapped for the warm spare after 10 looks or 30 minutes |
| Model choice (Sonnet default, Opus) | implemented, plus Haiku, Codex CLI, Gemini CLI and local model servers |
| Re-aim mid-meeting (edit the lead) | implemented: goal, brief, role, style editable while recording |
| ESCALATE.log | implemented as "Needs your attention" in the panel and coach.md |
| [SYS] capture notes in the transcript | implemented: device and catch-up notes in live text and to the coach |
| LEAD file: Me / Remote names, hotwords, questions table | implemented: the brief (paste or file) |
| fix_names (brief names split or misspelt by ASR) | implemented on live text |
| Any-of language set (vi, ja) | implemented: "Vietnamese or Japanese", "Vietnamese, English or Japanese" |
| slide-cap / meet-watch slide pictures with revisit dedupe | implemented: Save slides from the meeting window (off by default) |
| WAV header repair after a crash (retranscribe repair_header) | implemented: `--repair-wav` |
| Retranscribe a saved meeting | implemented: Transcribe again |
| Mic and speaker capture, device follow and reopen | already in RecBox |
| Silero speech cuts, junk and repeat filters, echo tag, [?] unsure words | already in RecBox |
| Mid-meeting language change | already in RecBox (the language picker, live) |
| Full transcript after the meeting | already in RecBox |
| Whisper prompt / hotwords from the lead | not done: RecBox runs Whisper with no initial prompt, by the owner's choice; brief names are fixed after recognition instead |
| "Language:" line in the lead | not done: the language picker on the main screen does this |
| Single-instance lock, restart with time offset | not done: one app process records and keeps its own clock |
| Start detached from the terminal (WMI) | not needed in an app |
| Meeting auto start/stop | not done: the kit does not do it either; you press Record |

## Updates

RecBox checks GitHub Releases of [ikuyarihS/rec-box](https://github.com/ikuyarihS/rec-box) when it starts (switch
in Settings), downloads a newer version in the background and shows "Update ready". **Restart to update** finishes
it. Updates are deltas, usually far smaller than the installer. This works for copies installed with
`RecBox-win-Setup.exe` and for the unzipped `RecBox-win-Portable.zip` (Velopack updates the portable folder in
place). A copy Velopack does not manage (for example a bare `dotnet publish` folder) shows "New version X available"
with a link to the release page instead.

## Cut a release (for whoever ships it)

Releases are built and published by GitHub Actions (`.github/workflows/release.yml`) when a version tag is pushed:

```powershell
git checkout main
git pull
git tag v1.2.0            # the next version: v<major>.<minor>.<patch>
git push origin v1.2.0
```

The workflow builds on `windows-latest` with .NET 11, downloads the previous release (so Velopack makes a delta),
runs the tests, runs `build.ps1 -Version 1.2.0`, and uploads `RecBox-win-Setup.exe`, `RecBox-win-Portable.zip` and
the update feed (`releases.win.json`, `*.nupkg`) as release `v1.2.0` with the repo's `GITHUB_TOKEN`. The version
comes from the tag only, so there is nothing else to bump. Every running copy sees the update on its next start or
on **Check now**.

### Build locally

Needs the .NET 11 SDK on Windows.

```powershell
./build.ps1 -Version 1.2.0
```

- `Releases/RecBox-win-Setup.exe`: the one file people install.
- `Releases/RecBox-win-Portable.zip`: runs without installing; updates itself too.
- `Releases/releases.win.json` and `*.nupkg`: the update feed.

The update feed is baked into the build by `-UpdateUrl` (default `https://github.com/ikuyarihS/rec-box`);
`UpdateUrl` in `settings.json` overrides it. To host the feed elsewhere, copy the `Releases` folder to any static
web folder and build with `-UpdateUrl https://your.host/recbox/`. Uploading by hand:
`dotnet vpk upload github "--repoUrl=https://github.com/ikuyarihS/rec-box" "--token=<token>" "--outputDir=Releases" --publish "--tag=v1.2.0"`
(the `--opt=value` form avoids an argument-splitting problem in Windows PowerShell).

Installer and updates are made with [Velopack](https://velopack.io). Builds are not code-signed, so Windows
SmartScreen may ask "Run anyway" on the first install.

Set `RECBOX_ARTIFACTS` to put build output on another drive.

## Why a desktop app and not UWP

RecBox records system audio with WASAPI loopback capture of the whole playback mix (NAudio's
`WasapiLoopbackCapture`), a Win32 desktop audio API. It is therefore a regular .NET 11 WPF desktop app, styled with
[WPF-UI](https://github.com/lepoco/wpfui) to look like a Windows 11 app (Mica background, Fluent controls, follows the
light or dark system theme). A desktop app also installs from a plain Setup.exe with no Store or certificate setup.

## Where things live

| What | Where |
|---|---|
| Recordings | `Documents\RecBox` (Settings, Files) |
| Settings | `%AppData%\RecBox\settings.json` |
| Whisper models | `%AppData%\RecBox\models` |
| Log | `%AppData%\RecBox\logs\recbox.log`: start (version, Windows, CPU with AVX/AVX2, RAM, graphics cards), device choices and switches, record start/stop, saved files, transcription start/end with the runtime and the worker exit code, update checks, errors. Rolls at 1 MB, 5 files kept |
| Worker log | `%AppData%\RecBox\logs\worker.log`: everything the transcription worker and whisper.cpp print (rolls the same way) |
| Crash files | `%AppData%\RecBox\logs\crash-<time>.txt`: stack trace and PC details of any unhandled error (newest 10 kept) |
| Diagnostics | Settings, Help and diagnostics: **Open log folder**, or **Copy diagnostics** (one zip of logs, crash files, settings and PC details, never audio, copied to the clipboard to paste into a chat or email) |
| Coach prompt files | `%TEMP%\recbox-coach-<pid>-<id>.md`: the coach prompt of one Claude Code session (or of one plain call when a session fails), deleted when that session or call ends; leftovers of a crashed run go at the next start |
| Boost restore file | `%AppData%\RecBox\mic-boost-<pid>.json`: the original mic values while recording, so a crash can be undone at the next start; gone after each recording, except for a value that could not be restored yet, which stays (also as `mic-boost-left-<id>.json`) until a start can restore it |
| App | `%LocalAppData%\RecBox` (installed by Setup.exe) |

Set the environment variable `RECBOX_HOME` to keep settings, models, logs and recordings in one other folder.

## Known limits

- Live text is less accurate than the transcript after Stop (short pieces, no context between them), and a word cut
  at a piece boundary (at a pause, or at the 4 s cap when nobody pauses, at most about 4 s apart) can be lost. Its times follow the recording clock and can be off by a fraction of a second.
- The echo check before decode keeps the last 2 minutes of system audio. When live text is further behind, a queued
  mic piece has no system audio left to compare: the check is skipped for it (logged, counted in the stop line of
  the log), it is decoded, and remote speech can then make a line twice.
- After a Windows logoff or restart during a recording, the recording is saved first; the live text keeps only
  what was transcribed by then.
- A settings file from 1.0.x keeps the model you had chosen; pick Auto in Settings to let RecBox choose.
- A device switch leaves a gap that is filled with silence. When Windows changes the default device the gap was
  about 0.3 s in tests. When a chosen device (not "Default") is lost, RecBox retries it first, and the gap was
  1.8 to 2 s in tests; if it does not come back, RecBox moves to the Windows default about 3 s after the loss.
- Closing the window while it is saving waits for the save to finish, then closes. A transcript that was still
  running is marked `interrupted` in `session.json` and resumes at the next start.
- While recording, each source is written to temporary part files whose WAV header is refreshed every 5 s, so a
  crash or power loss leaves playable parts in the folder; the final merge happens when you press Stop or close
  the window.
- Records the whole system mix, not a single app.
- A mic volume you change by hand during a recording is put back to its value from before the recording.
- A hardware boost is found by the word "boost" in the driver's control name; a driver that names it otherwise only
  gets the volume raise.
- Windows 10 or 11, x64.

## Changelog

- 1.3.9: A Windows restart no longer turns the graphics card off. A speech worker that Windows or a closing RecBox
  ends is "interrupted": no retry on the processor, and the transcript resumes at the next start (also one that 1.3.8
  marked `failed` for this reason). After a real failure the card is tested with a short clip at the next start and used
  again when it works; only 3 failures within 14 days keep it off. This also covers a card an older version turned off;
  a switch you turned off yourself stays off. The main page says when live text runs on the processor while a graphics
  card that fits is turned off, with one button to turn it on during the recording. When Windows shuts down during a recording,
  the live text, its translation, the speaker names and the language are saved with the sound.
- 1.3.8: Smaller recordings. The full-quality tracks are mono and saved as Opus at 64 kbps, 48 kHz (`mic.opus`,
  `speaker.opus`, `mixed.opus`) instead of 48 kHz stereo 16-bit WAV: on a 39-minute meeting a recording folder went
  from 2419 to 85 MB per hour once the transcript is done (96 % less), each full track from 691 to about 28 MB per
  hour. New setting **Lossless audio files (FLAC)** (off by default): mono FLAC, every sample kept, about 323 MB per
  hour in all. The 16 kHz speech copies the transcript reads are made byte for byte as before, so the transcript is
  the same, and are removed once it is done; new setting **Keep speech copies** (off by default, replaces "Speech
  copies") keeps them and `mixed_16k.wav`. The old "Speech copies" switch does not carry over from 1.3.7: turn on
  **Keep speech copies** if you want the 16 kHz files. A track that cannot be encoded keeps its WAV and says so in
  `session.json`; a WAV that something holds open when it should go stays, listed in `session.json` with a warning; a
  track without a single sample stays a WAV. `session.json` is written before the encoding starts (listing the WAVs)
  and again after it, and a WAV (or a temporary 16 kHz copy) is removed only once a `session.json` that no longer
  names it is written: if `session.json` cannot be written then (something holds it open), the file stays, listed. So
  a crash or forced restart while saving leaves a folder RecBox lists and transcribes (its transcript resumes at the
  next start); unfinished `.opus.tmp` / `.flac.tmp` files are removed when the folder is opened. Opus and FLAC files
  decode to exactly as many samples as were recorded (no extra silence at the end) and play cleanly in ffmpeg and
  libsndfile. The transcript, its resume, the silent-track check and `--replay` read Opus and
  FLAC tracks when a recording has no 16 kHz copies. `session.json` gives each track's `codec` and says while the
  speech copies are temporary.
- 1.3.7: Fix: the divider between the main page and the live text panel could be dragged without end, pushing the panel off the right edge of the window. It now stops where the main page reaches its smallest width.
- 1.3.6: Redesigned main page, easier to read and shorter to scroll. The record button (a little smaller) now sits
  beside the state (Ready, Recording, Saved), the timer and the hint, instead of above them. The choices are split
  into two groups with a heading each: Sound (microphone, system audio, spoken language) and Text and coach
  (transcript after Stop, live text, live coach, Translate to). The spoken language search and list are folded:
  Change opens them in place, Done closes them (and clears the search); the checked languages and what Auto picked
  stay in view; the checked languages and the list use the whole row width, so nothing is cut at the smallest
  window. The English / Tiếng Việt switch in the title bar and the Live text / Coach tabs show the picked one filled
  with the accent colour, in light and dark. The live text panel's status
  pill and its on/off switch have their own line, so they never run under the copy and hide buttons, and the spoken
  language box there is full width. A value too long for its box ends in "..." with the whole value on hover. While
  recording, the microphone and system audio show the device in plain readable text (the picker comes back after
  Stop). Writing the transcript shows a progress bar next to Cancel: it moves until the first part or track is done,
  then shows the percent done (rounded down, so 100% only when done) and about how long is left once that can be told
  (a recording in parts or with two tracks). The coach's "Say or ask now" card has a
  plain border and a heading. The language list and the coach's meeting setup fade in when they open. Nothing was removed: recording, live text, the
  coach, Translate, settings, the tray, update checks and the replay tool work as before. The screenshots
  (`--render-ui`) now also draw each view at the window's smallest width and the open language list, and log any
  text that does not fit its line and anything else the layout cuts (a chip, a search box's hint).
- 1.3.5: Back to basics, the meeting kit's way. Live text cuts speech like the kit: a pause of 0.45 s or more after
  speech ends a piece (cut 0.1 s after the speech), the speech check runs every 0.3 s once 2 s are buffered, and a
  piece that reaches 4 s is cut at its latest pause that ends within its last 1 s (0.05 s after it), else at 4 s.
  The kit cuts at 8 s at its longest pause, which can be 4-7 s back, so that speech waited for the next cut (on the
  10-minute replay clip live text was 5.2 s behind at 95 % with the kit's 8 s cap); 1.3.3 and 1.3.4 also cut at the
  longest pause, at 4 s. In an offline simulation on that clip the wait after a cut at 95 % fell to about 0.6 s,
  at most 1.0 s. The live engine still decodes one silent second
  when it loads, so the first real piece does not pay for it. The coach keeps its free local filter (questions,
  numbers, action words, meeting terms; lines within 2.5 s go together), so no model call runs on every line, and
  Claude Code now runs as one session kept open with a warm spare: a wake is one more turn of a running session,
  not a new start, and a dead or worn-out session is swapped for the spare. `--coach-replay` now reports wakes,
  model calls, the cue delay from speech end to cue (median and 95 %) and tokens; `--provider fake` costs nothing.
  Measured on a 10-minute Japanese and Vietnamese replay (RTX 3060 Laptop, Large v3 Turbo): live text 0.9 s behind
  the end of the speech (median) and 2.2 s (95 %; 1.3.4: 1.1 s and 2.8 s), 0 s skipped, the first word on screen
  4.7 s after it was said (median; 1.3.4: 4.8 s), the graphics card busy 21.5 % (1.3.4: 26.4 %). The coach replay of
  that live text with `--provider fake`: 56 wakes, 56 model calls, answer 3.3 s after the speech end (median) and
  4.2 s (95 %); only 3 of the answers were cues (3.3 s and 4.0 s), so the cue figures rest on few cues. Neither
  counts the time Claude itself takes to answer.
- 1.3.4: No live speech lost to a worker crash: a piece being decoded when the faster-whisper worker crashes goes
  back to the queue and the next engine decodes it; only a piece that already crashed one engine becomes a "could not
  transcribe" note (1.3.3 noted it at once). The "thanks for watching" filler (ご視聴ください, ご視聴ありがとうございました,
  視聴して頂きありがとうございました, チャンネル登録よろしくお願いします and the like, also with 御, commas or spaces) is
  dropped from live text and the transcript, but only when it is the whole line after spaces and punctuation are
  taken out: a sentence with other content ("録画をご視聴ください", "...、では次の議題に入ります") is kept. A
  reduced-window decode that fails is decoded once more with the full 30 s window, and a decoder state that cannot be
  made frees the held ones and is made once more, instead of failing the piece. Old faster-whisper worker scripts of
  other RecBox versions (older than a day, read-only too) are removed from the temp folder. `--replay` removes an
  earlier `live-kit.txt` in its folder even when read-only, and says so when it cannot. `tools/run-hidden.ps1`: when
  the Windows process query fails, the GPU guard checks process names instead and logs which check it used; it never
  reads a failed query as "not busy". The live log names the language of each piece. Language reuse per speaker
  (skipping language detection after the first pieces) was tried and left out: on a 10-minute Japanese and Vietnamese
  replay every variant lost speech that 1.3.3 kept; with a language set such as vi,ja live text still detects the
  language of every piece (Auto and a single language work as in 1.3.3). The same
  replay on 1.3.4: 274 lines as 1.3.3, lag 95 % 2.9 s (1.3.3 3.0 s), nothing skipped, the filler line gone.
- 1.3.3: Live text at the meeting kit's speed. Cause of the 1.3.2 lag (3-77 s on 2026-12-04): pieces cut only after
  8 s, remote speech decoded twice (the mic hears the speakers; the echo tag came after decode), one serial queue,
  and the live worker below normal priority on a busy GPU. Now: cuts at a 0.35 s pause or at most about 4 s; a mic
  piece that follows the system audio of the same moment is skipped before decode (the owner's own speech still
  makes a line); the live worker runs at normal priority. No lost live speech: 1.3.2 skipped speech at 60 s behind
  (72 s and 60 s were lost on 2026-12-04); live text now keeps every queued piece at any lag, decodes queued
  pieces together (oldest first) and says the lag in the status line; the "skipped to catch up" note is gone.
  Live text keeps the quantized Large v3 Turbo (q5_0, 574 MB) on Vulkan; the whisper.cpp CUDA build was tried and
  left out (its CUDA 12 runtime is not on the PC, and its package adds about 285 MB). New `live-kit.txt` (kit format,
  see Live text). A second speech engine already
  on the graphics card is said in the live status, in the UI language. Unit tests cover the echo check, the 4 s
  cuts, the kit line format, catch-up at any lag and the live model choice.
  GPU load (also 1.3.3): on 2026-12-04 live text kept the RTX 3060 busy almost all the time, because whisper.cpp
  pads every piece to a 30 s window (a 4 s piece cost a 30 s encode) and remote speech was decoded twice. Live text
  now sets whisper.cpp's audio context per piece to the piece's length plus a margin (1500 = 30 s, about 50 per
  second), so a short piece no longer costs a 30 s encode; a piece whose reduced decode comes back empty or with a
  jump in the no-speech score is decoded once more with the full window. The transcript after Stop keeps the full
  30 s window. The live worker now really runs at normal priority (the first 1.3.3 builds still lowered it from
  inside the worker); the transcript worker after Stop stays below normal. `tools/run-hidden.ps1` holds a replay
  only while another RecBox live worker or replay, or the meeting kit (python live.py), runs; browsers and local
  AI servers on the card no longer block it. `--replay` samples nvidia-smi `utilization.gpu` every second (hidden,
  killed after 3 s when slow) and writes `gpuBusyAvg`, `gpuBusyP95` and `decodeMsPerAudioSecond` to
  `replay-pc.json` and its log; without nvidia-smi they read "unmeasured", never 0. The GPU warning in the live
  status now comes from the translated texts like every other status line.
  Live text engine (also 1.3.3): the 1x replay of 2026-12-04 on whisper.cpp still lagged (median 18.6 s, 95 % 64.7 s)
  while the GPU sat idle about 90 % of the time (average 10.4 % busy): whisper.cpp itself needed 0.68 s of decode per
  second of audio. When Python with faster-whisper and ctranslate2 and a CTranslate2 model folder are on the PC
  (looked up in `RECBOX_FW_PYTHON` / `RECBOX_FW_MODEL`, then `E:\Programs\Python\Python312`, the per-user Python 3.11
  to 3.13, and `D:\models\fw-large-v3-turbo` or `E:\models\fw-large-v3-turbo`), live text now runs on faster-whisper
  (int8_float16 on CUDA, the meeting kit's engine and decode settings) in a hidden python worker with the same echo
  check, catch-up, `live-kit.txt` and lines. Nothing is installed; `RECBOX_FW_OFF=1` forces whisper.cpp. whisper.cpp on
  Vulkan stays the fallback: when faster-whisper does not start or crashes twice, whisper.cpp takes over (a piece
  that was being decoded when the worker crashed becomes a "could not transcribe" note, as before); when faster-whisper
  answers the same piece with an error 3 times in a row, whisper.cpp takes over and decodes that piece again.
  whisper.cpp live text now uses greedy sampling. Settings names the engine and the model that really run ("Large v3
  Turbo on the CUDA device 0 (faster-whisper on CUDA)"); the status line names the model and the device. The
  faster-whisper worker logs encode and decode time per piece; the whisper.cpp worker logs them as one number.
- 1.3.2: "Check now" pressed while the start-up check is still downloading an update waits for that check
  instead of starting a second one (1.3.0 and 1.3.1 showed "Could not reach the update server" although the download
  worked); a downloaded update is not checked again; another update holding the lock says so. The Updates card shows a
  progress bar and "Downloading version X: N %" while an update downloads.
- 1.3.1: Silence fillers ("と言いませんでした" and variants) dropped as whole lines in live text and the transcript;
  short fillers ("Thank you.", "ありがとうございました") dropped only over quiet audio; a line repeated inside 120 s of
  quiet audio is dropped even with other lines between; Japanese repeat rules count two characters as one word;
  silent tracks (peak at or below -70 dB) are found by level; mixed language picks the decode with the higher
  avg_logprob per chunk (filler lines and empty time score -2.0). The full transcript skips a silent track (never
  decoded) and drops a line repeated over quiet audio (Whisper no-speech p >= 0.5) like live text does. Auto no
  longer runs the one-time processor speed baseline on a recording longer than 10 minutes: the card is kept and
  the baseline waits for a short recording (the 72-minute meeting of 2026-12-01 was lost to it). The coach note
  language defaults to Vietnamese with the Vietnamese interface (1.3.0 wrote "same as the meeting", so a
  Japanese meeting gave a Japanese coach.md); a language you pick is kept as your default. An unknown recording
  length never runs the processor baseline (the card is kept; session.json's length is used when no track reads).
  The full transcript of a recording over 10 minutes, or of a mixed set, runs in 10-minute parts with a checkpoint
  (transcript.checkpoint.json): closing RecBox while it runs asks first (Keep running: the window minimizes and
  closes itself when the transcript is done / Stop and resume later / Cancel), and an interrupted transcript is
  queued again at the next start and goes on from its last finished part, never from zero. Mixed language (two or
  more languages checked, e.g. vi + ja): the full transcript cuts each part into 30 s windows, decodes every window
  once per checked language and keeps the decode with the higher avg_logprob (LanguagePick), then the filters run.
  To keep the cost near one decode, each part first decodes every window in the language that won most windows so
  far; only a window scoring below -0.45 there is decoded in the other checked languages (40 windows of the
  2026-12-01 meeting: 21 skipped the second decode, none of them would have picked the other language).
  Live text does not double-decode (two decodes per piece would double the live GPU load): it decodes each piece
  once within the checked set, so the per-window pick is in the full transcript only. Live text: the quiet-audio
  rules (silence fillers, a line repeated within 120 s) now apply to live lines too (low level or Whisper's
  no-speech p >= 0.5). Live lag: 1.3.0 skipped old speech only at 180 s behind, so the 2026-12-01 meeting drifted
  to 115.5 s with no skip; live text now skips at 60 s behind (keeping the last 20 s), said in the status line and
  as a note in the text. Main screen: the spoken-language dropdown is a searchable multi-select of every Whisper
  language (native and English names, search ignores diacritics), checked ones shown as removable chips with Clear
  all (playbook Z-13); none = Auto, one = that language, two or more = mixed; a saved "vi+en" becomes vi, en.
  Meeting setup: a heading, goal, brief and the coach note language in view with a line saying it is saved, role,
  style and instructions folded under "More options" (progressive disclosure), labels outside every field
  (playbook F-4), an empty-state line for the language picker (playbook F-1). Built on .NET 11 (was .NET 8).
  `--replay` takes `--language` (e.g. `vi,ja`) to replay a recording in a checked language set.
- 1.3.0: Live coaching, off by default: it reads the live text and writes cues (at most one per 3 minutes, also
  as a quiet notification), answers to your brief's questions, next steps and notes in a Coach tab of the live text
  panel, saved as coach.md and coach.json with a `coach` entry in session.json. Per meeting: goal, brief (paste or
  file), role, style presets plus your own words, output language. AI: a tool on this PC with your own sign-in
  (Claude Code, Codex CLI or Gemini CLI; the last two not yet tried with the real tools) or a local model server
  (Ollama, LM Studio); no API keys and no cloud API calls; each tool's default model or one you type, Sonnet,
  Haiku or Opus offered for Claude Code; running calls and tokens on screen (no prices) with a tokens-per-hour
  estimate before you start; at most 300 calls per recording. The privacy line names the vendor when text leaves
  the PC. The whole interface in Vietnamese or English, following the Windows display language, switched live from
  the title bar and remembered. Translate to: Off, English (Whisper, offline) or Vietnamese, Japanese, Chinese,
  Korean, French, German or Spanish through the chosen AI tool, as a default in Settings and per recording on the
  main screen; live lines keep the original with the translation, `transcript.<lang>.md` after Stop, recorded in
  session.json; an old "Translate to English" setting carries over. Fixes in this release: AI tools run in a job
  object and are killed with everything they started on Stop, on pause and at exit (also when RecBox is killed),
  their temp prompt files are deleted and stale ones swept at start, and local server requests are cancelled; the
  tray icon is removed at exit; the coach is finished even when saving a recording fails; with Auto language the
  junk filter uses the detected language plus English; answers kept in the prompt are capped and only open and
  recent questions are sent; the replay labels lines by mic or system audio; fillers with long dashes are caught;
  diagnostics drop the meeting brief and any keys from settings.json. Also from the meeting kit: names
  from the brief on live text with the kit's name fix, device notes in live text, "Vietnamese or Japanese" language
  sets, slide pictures from the meeting window, Transcribe again, `--repair-wav` and `--coach-replay`.
- 1.2.0: Live text and the transcript reach the meeting kit's quality on a real meeting (replay table above;
  measured on an RTX 3060, not yet on a GTX 860M; on a 4-core processor profile the transcript is near it in 3
  of 5 windows and slower than real time): the separate graphics card is picked by its type and
  memory (never the integrated one), the spoken language is set once per recording (Auto votes over the first
  minute, a fixed language, or Vietnamese + English), Medium is added and Auto picks Large v3 Turbo on a card that
  holds it, never Tiny or Base beyond English. Silero cuts speech; tags, stock phrases, other scripts and repeats
  are filtered, unsure words marked `[?]` and mic echo marked; beam search on the graphics card, no carried-over
  text, temperature fallback. Falling behind decodes queued speech together instead of switching to Tiny. On the
  graphics card the transcript decodes the same short pieces as live text. `--replay` measures a saved recording.
  A log that cannot be written rolls and is capped like recbox.log; diagnostics keeps its 5 newest zips.
  mixed.wav and the 16 kHz copies no longer clip. recbox.log moves to its own file and says why if it cannot be
  written. The main screen holds the per-recording choices (sources, language, transcript, live text, translate)
  with what Auto picked, plain states with a transcript progress bar and Cancel, and live text as a side panel.
- 1.1.0: Runs on lower-end laptops: a Tiny model and an Auto model choice (the new default) that picks by RAM,
  the graphics card's own memory, processor cores and AVX2; the graphics card only when it has room (never
  integrated graphics); one core left free and the worker below normal priority; a hardware table above.
  New Live text screen: what is said while recording, You and Others with times, auto-scroll, Copy all,
  Translate to English, lag shown; saved as live-transcript.txt and .json beside the recording.
- 1.0.1: Boosts the mic to maximum while recording and restores it afterwards, filters hum and peak-normalizes the
  16 kHz copies (at most +12 dB), reads the level meters in dB for every capture format, and warns "Mic is very quiet".

## Project layout

```
src/RecBox.Core   capture (NAudio WASAPI), device watching, segment merge, 16 kHz copies, mix, session.json, Whisper
src/RecBox        the WPF window (WPF-UI), settings, Velopack updates
build.ps1         publish + installer + update feed
.github/workflows/release.yml   on a v* tag: build, pack, publish the GitHub release
```
