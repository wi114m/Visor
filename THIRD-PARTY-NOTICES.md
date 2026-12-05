# Third-party notices

Visor uses or runs the following third-party software. Each keeps its own licence.

## OpenJarvis (optional agent backend)

- Project: https://github.com/open-jarvis/OpenJarvis
- Copyright: Open Jarvis Contributors
- Licence: Apache License 2.0. The full text is in `licenses/OpenJarvis-LICENSE.txt` next to Visor.exe
  and in `jarvis/LICENSE` in the source tree.
- How Visor uses it: the source is included as the git submodule `jarvis/`. **No OpenJarvis files are
  modified.** Visor starts the unmodified `jarvis serve` as a separate local process. It writes its own
  configuration file to `%AppData%\Visor\openjarvis\config.toml` and talks to the process only over its
  HTTP API on 127.0.0.1. The upstream project has no NOTICE file.
- If files in `jarvis/` are ever changed, each changed file must carry a prominent notice saying it was
  modified (Apache-2.0, section 4(b)), and those changes will be listed here.

## Built-in language model

- llama.cpp and LLamaSharp (MIT): run the built-in model inside Visor.
- Qwen2.5-0.5B-Instruct by Alibaba Cloud (Apache-2.0): the default model file. It is downloaded separately
  into `%AppData%\Visor\models` and is not distributed with Visor.

## Speech and audio

- whisper.cpp / Whisper.net (MIT): speech recognition. The Whisper models are by OpenAI (MIT).
- Piper (MIT): neural text-to-speech. Each Piper voice has its own licence on its Hugging Face model card.
- NAudio (MIT): audio capture and playback.

## Cloned voices (optional)

- Coqui TTS / XTTS-v2: the model is under the Coqui Public Model License (CPML), which allows
  **non-commercial use only**. It is installed separately in `VoiceClone/` and is not distributed with Visor.

## Other

- Anthropic C# SDK (MIT): used only for the optional Claude brain.
- Ollama (MIT): optional, runs separately as a model server for OpenJarvis.
