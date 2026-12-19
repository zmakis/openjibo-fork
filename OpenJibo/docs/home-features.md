# Home features in this fork (zmakis/openjibo-fork)

Extra features running on a home Jibo with a self-hosted OpenJibo server and Claude as
the brain. Everything is opt-in or has a switch in `.env`. See `.env.example` for all settings.

## Claude brain
- One Claude Messages API call per question. Claude can answer directly (with a mood),
  ask Jibo to run one of his own skills (the `jibo_command` tool), or search the web for
  current events (`OPENJIBO_WEB_SEARCH`, `OPENJIBO_WEB_SEARCH_MAX_USES`).
- Answers come back without "According to ..." prefixes.

## Expressions
- Answers can carry a mood (happy / sad) plus a jiboji, emoji or gesture.
- Emoji are eye-only, so the spoken words are wrapped inside the `<anim>` tag; that keeps
  the picture on screen while Jibo talks.

## Live camera vision ("what do you see")
- See-questions take a fresh photo from Jibo's own camera through the robot's local media
  service and send it to the AI. Set `OPENJIBO_JIBO_CAMERA_URL=http://<jibo-ip>:8486`.
- The camera needs about 2 minutes to be ready after a robot or server restart.

- Photo questions can use their own, faster model: `OPENJIBO_VISION_MODEL=claude-haiku-5-5`
  (log: `Photo question: using ...`).

## Camera light (base light ring)
- While Jibo describes a photo he just took (or learns a face), his base light ring glows
  white, like a recording light. It uses the yoga skill's LED-only animation:
  `<anim cat='yoga' filter='light-ring-only, breathing' layers='LED' nonBlocking='true' />`.
- The glow plays while he answers, not at the exact moment of the photo.
- Turn off with `OPENJIBO_LIGHT_RING_ON_PHOTO=false`.

## Face memory (server side, local)
- The `faces` container (OpenCV YuNet + SFace, no cloud) learns family faces. Face data stays
  in the `faces-data` volume.
- Teach someone: say "learn Makis face", or run
  `docker compose --profile self-hosted exec faces python /app/teach.py Makis` 3-5 times,
  turning the head slightly each time. `--list` and `--forget NAME` also work.
- "Who am I" / "what do you see" then use the names.
- "I'm Makis" phrases are caught on the robot and never reach the server, so use
  "learn X face" instead.
- Strictness: `OPENJIBO_FACES_MATCH_THRESHOLD` (default 0.36). `docker compose logs faces`
  shows the match scores.

## Jibo's own face/voice ID in AI answers
- With each turn the robot sends `context.runtime.perception` (`speaker`, `peoplePresent`).
  OpenJibo maps those IDs to loop first names, and the name is now passed to the AI.
- When a fresh photo's face memory names someone different, the AI trusts the photo.
- Check it: `docker compose logs -f api | grep "Robot perception"`.

## Home location override
- If Jibo reports the wrong city or time zone (for example a robot first set up abroad), set
  `OPENJIBO_HOME_LATITUDE`, `OPENJIBO_HOME_LONGITUDE`, `OPENJIBO_HOME_LOCATION_NAME` and
  `OPENJIBO_HOME_TIMEZONE` in `.env`. Home weather, greetings, stats days and time answers from the
  server then use them. Jibo's own on-screen clock still comes from the robot.

## Morning hello
- Jibo's own "I see you" greetings mostly stay on the robot, so the hello rides on the first
  answer of the day: "Good morning, Makis! It's Wednesday, December 9. Right now it's 3 degrees with
  light snow..." then the answer, then a fun fact (plain spoken answers only; weather cards and skills
  are left alone).
- If his greeting does reach the server, the first one of the day also gets the weather and a fun fact.
- Off switch: `OPENJIBO_MORNING_HELLO=false`. Log line: `Morning hello: added ...`.

## House report (Home Assistant)
- "Hey Jibo, house report", "how's the house?", "which lights are on?": Jibo reads Home Assistant
  and says which lights are on, and shows them as text on his face. Read-only.
- Set `OPENJIBO_HA_URL` (e.g. `http://<ha-ip>:8123`) and `OPENJIBO_HA_TOKEN` (a long-lived access
  token from your Home Assistant profile) in `.env`. Without them the phrases go to the AI as usual.

## Lights and thermostat (Home Assistant Assist)
- "Hey Jibo, turn off the office light", "turn on the kitchen lights", "set the thermostat to 21":
  when this Jibo has no linked Home Assistant companion app, the sentence goes to Home Assistant's own
  built-in Assist (`/api/conversation/process`) with the house report's URL/token, and Jibo speaks
  Assist's reply ("Turned off the light"). Only sentences already recognised as light/thermostat commands.
- The lights must be exposed to Assist (Settings → Voice assistants → Expose). Optional
  `OPENJIBO_HA_JIBO_AREA=Office` makes "turn off the lights" mean Jibo's room. `OPENJIBO_HA_ASSIST=false`
  turns it off. Log lines: `HA Assist: "..." -> action_done`.

## Harmony activities (Home Assistant)
- "Hey Jibo, turn on Rogers TV" (also *start*, *put on*, *switch to*, *watch*, *listen to*): Jibo sets the
  Harmony hub's activity selector in Home Assistant to that activity and says "Starting Rogers TV."
- "Hey Jibo, turn off the TV" / "turn everything off": selects `power_off`. While Jibo TV plays on his face,
  the same words stop Jibo TV instead.
- "Hey Jibo, what can I watch?": he says the activities and shows them as squares on his face (needs the TV
  helper); the current one is green, plus a Power off square. A tap starts it.
- Set `OPENJIBO_HA_HARMONY=select.<your hub>_activities` (find it in Home Assistant, Developer tools → States).
  Uses the house report's `OPENJIBO_HA_URL` / `OPENJIBO_HA_TOKEN`. Jibo changes only that one selector.
- Only whole activity names are claimed ("turn on the kitchen light" is left alone). Built-in extra names:
  cable/Rogers, satellite/Bell, Shield/Nvidia, movie/Blu-ray, jukebox, CD, tape/cassette; add your own on the
  settings page, House tab. The activity list is read live (cached 60 s); if the hub loses its list, Jibo uses
  the last good one. Log lines: `Harmony: start ...`, `Harmony: tapped ...`.

## Greek news + settings page
- "Hey Jibo, read me the Greek news" / "Greek headlines": reads the ticked Greek newspapers' RSS
  feeds, the AI translates the headlines into English for Jibo's English voice, and the original
  Greek headlines show on his face.
- Pick papers on the settings page `http://<vm-ip>:8080/jibo-settings` (user `jibo`, password
  `OPENJIBO_SETTINGS_PASSWORD`). Built in: ERT News, Ta Nea, To Vima, Proto Thema, ERT,
  Oikonomikos Taxydromos, Dimokratia, Avgi, Documento; you can add any other RSS feed.
  Changes apply from the next question, no restart. Saved in `/data/jibo-settings.json`.

## Jibo TV ("show me Alpha")
- "Hey Jibo, show me Alpha" plays a live TV channel on his face; "Hey Jibo, stop TV" (or tapping
  his screen) stops it; "what channels do you have" lists them. It also stops by itself after the
  time set on the settings page (default 120 minutes).
- While TV plays Jibo only answers TV commands ("stop", "stop TV", "show me ...", "show me the
  channels", and TV volume: "volume down", "louder", "volume 30 percent", "mute" - this changes only
  his "Media Out" knob, so his own voice stays as loud): his microphone hears the TV and can wake on it, so everything else is ignored instead of
  answered over the TV. (The wake itself happens on the robot, so the sound may still dip briefly.)
- Sound: Jibo's old Chrome goes silent after voice commands, so by default the `tv` service sends the
  TV sound straight to his media sound channel (`aplay -D MediaOut` over SSH) and the picture plays
  muted. `OPENJIBO_TV_SOUND_OFFSET_MS` nudges lip sync; `OPENJIBO_TV_SOUND=chrome` goes back to Chrome.
- Touch: "Hey Jibo, show me the channels" (or "Jibo TV", "TV menu") puts a grid of channel squares on
  his face; tap one to watch, tap the picture to go back to the grid, "✕ Close" to leave. An untouched
  grid closes after 2 minutes.
- How it works: Jibo's face is an Electron (Chrome 53) page. It plays H.264 but not H.265, and it
  rejects modern https certificates. So the `tv` service converts the one channel being watched
  with ffmpeg (H.264, 540p, ~1.2 Mbit/s, plain http HLS on port 8091) and, through an SSH tunnel to
  Jibo's remote-debugging port, puts a full-screen hls.js player over his face. Nothing on the robot
  is changed; restarting Jibo undoes it. Tested: 540p plays with under 1% dropped frames.
- Channels: settings page, "Jibo TV channels". Add one (name, other names the speech recogniser may
  hear, `.m3u8` address) or paste a whole M3U playlist. Addresses stay in `/data/jibo-settings.json`,
  never in the code.
- Setup: `OPENJIBO_TV_URL`, `OPENJIBO_JIBO_HOST`, `OPENJIBO_TV_SSH_KEY`, `OPENJIBO_TV_PUBLIC_BASE` in
  `.env` (see `.env.example`), then `docker compose --profile self-hosted up -d --build tv`.

## Robot status (settings page)
- The top of `http://<vm-ip>:8080/jibo-settings` shows Jibo's health, refreshed every 15 seconds:
  how long he has been awake, CPU load, memory, disk, every temperature sensor, battery/charger
  (charge, voltage, current, temperature, cycles), TV volume and whether TV is on.
- The TV helper reads it with one read-only SSH call (same key as Jibo TV) and caches it for 10 s;
  needs `OPENJIBO_TV_URL`, `OPENJIBO_JIBO_HOST` and `OPENJIBO_TV_SSH_KEY`. Values turn orange when
  something runs hot (70 °C+, battery 45 °C+) or low (battery under 20%).
- Motor angles/currents are not shown yet: they come from Jibo's body board, not from Linux files.

## Daily stats ("how was your day?")
- Say "Hey Jibo, how was your day?", "show me your stats", "how many conversations did you have"
  or "how was your week". Jibo says the numbers and shows them as text on his face.
- Counted per day (the robot's local day): conversations, answers from the AI, skills the AI
  picked, talks handled without the AI (jokes, timers, weather...), camera photos, faces
  recognised, who he talked with most and his busiest hour.
- Kept in `/data/jibo-stats.json` on the API data volume (about a year). Off switch:
  `OPENJIBO_STATS=false`.
- Sleep time and sounds heard happen inside the robot and aren't visible to the server yet.

## Speech recognition (Whisper)
- With `OPENJIBO_STT_WHISPER_LANGUAGE=auto`, short English was sometimes detected as Korean,
  Spanish or Polish. Now, if the detected language isn't in
  `OPENJIBO_STT_WHISPER_ALLOWED_LANGUAGES` (default `en,el`), the same recording is re-read
  as English. Set `any` to keep every detected language.

- GPU Whisper on another PC: `OPENJIBO_STT_WHISPER_SERVER_URL=http://<pc>:8090` (a Titan Xp answers in
  ~0.35 s vs 5-6 s on the VM CPU). The VM's own whisper-server stays running as a backup: if the PC
  doesn't answer within 8 s, turns use the backup and the PC is left alone for 5 minutes (no flapping),
  then tried again. Logs: `Whisper: main server ... not answering` / `... is back`.

## Server reliability
- `scripts/self-hosted/home-server-watchdog.sh` (installed by `install-watchdog.sh`) cleans
  disk space at 85% and restarts the HTTPS proxy if needed.
- Keep the Docker build cache: a rebuild takes 2-3 minutes with it and 10-15 without it.

## Upstream
- Synced with upstream OpenJibo (`git fetch upstream && git merge upstream/main`).
- Contributed upstream: PR #341 (weather, watchdog, Whisper profile; merged) and PR #342
  (live camera vision, opt-in).
