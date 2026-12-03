# AI Subtitle Translator for Jellyfin

A Jellyfin plugin that translates subtitles a title **already has** (for example Korean) into **English or German** with a language model, and saves the result as an `.srt` file next to the video. Made for K-dramas that only come with Korean subtitles, but it works for any source language.

The goal is subtitles you can actually read while watching, not a line-by-line machine translation.

## Why the result is readable

Most subtitle translators send the file to a model a few lines at a time. For Korean that goes wrong: the subject is usually left out (he? she? you?), levels of politeness carry meaning, and names and forms of address come out differently every few minutes.

This plugin works in four steps:

1. **Read the whole episode first.** The model lists the characters (name, gender, who they are to each other, how they address one another) and the recurring terms.
2. **Translate in blocks** of about 70 lines. Each block gets that cast list, the lines before it (with their translation) and the lines after it, so sentences that run over several subtitles stay one sentence and pronouns are right.
3. **Check and repair.** Every line must come back, exactly one for one. Missing or untranslated lines are asked for again. Lines that are on screen too briefly for their length are sent back once to be said shorter.
4. **Lay out for reading.** At most 42 characters a line, two lines, broken where a reader would pause.

For series, the cast list and glossary are stored per series, so a name is spelled the same way in episode 12 as in episode 1.

## Requirements

- Jellyfin **12.1 or newer** (built against 12.1, tested on 12.4)
- A language model to do the translating. **No subscription needed:**
  - **Google Gemini**: a free key from <https://aistudio.google.com/apikey> (Google account, no payment details). The free tier has limits per minute and per day.
  - **ChatGPT / OpenAI** or **Claude (Anthropic)**: paid per use with an API key (a ChatGPT Plus subscription does not include API access).
  - **OpenRouter**, **Groq**: one key, many models, some of them free.
  - **Ollama** or any other **OpenAI-compatible** address: a model on your own machine, free and private.
- The Jellyfin server must be allowed to write into the media folders (the `.srt` is saved next to the video).
- Source subtitles must be **text** (SRT, ASS/SSA, WebVTT, embedded or external). Picture subtitles (PGS, VobSub) cannot be translated.

## Install

1. In Jellyfin: **Dashboard → Plugins → Repositories → +** and add

   ```
   https://raw.githubusercontent.com/Niwu34/jellyfin-plugin-ai-subtitle-translator/main/manifest.json
   ```

2. **Catalog → AI Subtitle Translator → Install**, then restart Jellyfin.

## Set up

Open **Dashboard → Plugins → AI Subtitle Translator**. Everything is on one page and applies as soon as you press **Save** - no restart.

1. **AI service**: pick the service, paste the API key and press **Check key**. The plugin tells you whether the key is accepted, loads the models the key can use and picks a sensible model and backup model for you.
   - With a free Gemini key, the larger "flash" models are often overloaded; the "flash-lite" models answer reliably. The plugin switches to the **backup model** by itself when the first one is overloaded.
2. **Languages**: tick the languages to translate *from* (Korean, Japanese, ...) and choose English or German to translate *into*.
3. **Libraries**: tick the libraries to look in; none ticked means all.
4. **Schedule**: every day at an hour you choose, every few hours, or never (only when you press a button), and how many titles per run.

Under **Activity** you see what is being translated right now (with a progress bar and a Stop button), the titles waiting, and a search box to translate one particular film or episode straight away - also one that already has subtitles in your language, to compare.

The new track appears in the player as **AI - English** (or *AI - German*). The file is `<video name>.AI.en.srt`.

## What to expect

Tested on a 70-minute K-drama episode (689 subtitle lines, Korean to English) with a free Gemini key:

- about 5½ minutes, 21 API requests
- all 689 lines translated, none left in Korean, no line over 42 characters, never more than two lines
- character names consistent from the first to the last line
- 157 lines that were too long for their time on screen were shortened automatically

A bigger model gives a better translation; a small one is faster and cheaper. Jokes, wordplay and dialect are where models differ most.

## Privacy

The subtitle text of a title (and its name and synopsis) is sent to the service you choose. Nothing else leaves your server. With a local model (Ollama, LM Studio) nothing leaves it at all. The API key is stored in the plugin's configuration on your server.

## Settings

| Setting | Meaning |
|---|---|
| Service, API key | Which language model service translates; **Check key** verifies the key |
| Model, Backup model | The model to use, and the one to switch to when the first is overloaded three times in a row |
| Requests a minute | Keep low for free keys (default 8) |
| Translate from / into | Source languages; target English or German |
| Libraries | Limit to these libraries; none selected = all |
| Schedule | Every day at an hour, every N hours, or never; titles per run |
| Name of the subtitle track | Default `AI` |

## Build

Needs Docker only:

```sh
./build.sh 0.1.0.0      # -> dist/ai-subtitle-translator_0.1.0.0.zip
```

`TestHarness/` runs the translation engine on a single `.srt` without Jellyfin (see the top of `TestHarness/Program.cs`).

## Limitations

- English and German as target languages for now.
- Picture subtitles (PGS/VobSub) are skipped.
- A title that failed twice is not tried again until the server restarts.

## License

MIT
