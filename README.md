# Tokenkessel - local LLM server for Windows (fast Qwen4 HIP engine + llama.cpp)

Tray app with a status dashboard that runs a local, OpenAI-compatible LLM server with one of two backends:

- **Qwen4 Engine** (default): a bespoke HIP engine for **Qwen4-35B-A3B** (unsloth `UD-IQ4_XS`) on AMD RDNA3 (`gfx1100`,
  RX 7900 XTX), running natively on Windows. Based on [rdna3-qwen4-opt](https://github.com/Theblackcat98/rdna3-qwen4-opt)
  (C++20/HIP), with a Windows port and further optimisations.
- **llama.cpp**: `llama-server` (Vulkan build included) for other GGUF models, see
  [Other models with llama.cpp](#other-models-with-llamacpp).

"Tokenkessel" is German for "token boiler". The project was called *qwen4-hip-engine* until December 2026, see
[Updating from Qwen4Tray](#updating-from-qwen4tray). Unofficial community project, not affiliated with Qwen/Alibaba, AMD
or llama.cpp.

The Qwen4 Engine in short: **~150–195 tok/s output**, still ~157 tok/s at 124K context, roughly **twice as fast as
llama.cpp/Ollama** on the same card, OpenAI-compatible API at `http://127.0.0.1:8085/v1`.

> This file is the README of the project repository and is also put into the zip when the package is built.
> Everything up to and including "Notes" applies to the ready-made package; [Development](#development-project-repository)
> describes the repository (building, tests, benchmarks).

![Status dashboard of the tray app: output speed, prompt processing, MTP acceptance, GPU load and VRAM; mini widget at the bottom right](docs/qwe4-engine.webp)

---

## What does it run on?

This section and the measurements below are about the Qwen4 Engine; the llama.cpp backend has [its own section](#other-models-with-llamacpp).

### Graphics card

The engine is compiled for **`gfx1100`** only.

| GPU | Status |
|---|---|
| **Radeon RX 7900 XTX** (24 GB) | **tested**: all measurements below; all 40 MoE layers in VRAM, 128K context |
| Radeon RX 7900 XT (20 GB) | run by the upstream author on **Linux** (12 of 40 MoE layers offloaded, ~150 tok/s); not tested on Windows |
| RX 7900 GRE (16 GB), Radeon PRO W7800/W7900 | also `gfx1100`, but untested (GRE: much more offloading → slower) |
| RX 7800 XT / 7700 XT (`gfx1101`), RX 7600 (`gfx1102`), RDNA2/RDNA4, NVIDIA, Intel | **no** |
| Ryzen integrated graphics (e.g. 9950X3D `gfx1036`) | **no** – but it may coexist: the tray picks the discrete card (setting "GPU") |

Tested both as an internal PCIe card (desktop) and as a Thunderbolt 3 eGPU (laptop). Ideally the monitor is
connected to another GPU (e.g. the mainboard/iGPU output), so the XTX's VRAM stays free for the model.

### Model

Only **unsloth's Qwen4-35B-A3B-GGUF, quantisation `UD-IQ4_XS`** (two shards, 29.8 GiB, MTP draft head
`blk.40` built in). The kernels are tailored to exactly these tensor types and shapes
(IQ4_XS experts, Q5_K/Q6_K/Q8_0 dense); other quantisations (e.g. `Q4_K_M`, `Q8_0`), the original
safetensors release and other models do not load.

```
Qwen4-35B-A3B-UD-IQ4_XS-00001-of-00002.gguf   20,516,282,464 bytes
Qwen4-35B-A3B-UD-IQ4_XS-00002-of-00002.gguf   11,520,258,240 bytes   (both in the same folder)
```

**Getting the model** – from Hugging Face, repository
[unsloth/Qwen4-35B-A3B-GGUF](https://huggingface.co/unsloth/Qwen4-35B-A3B-GGUF), folder `UD-IQ4_XS`:

- In the browser: tab "Files and versions" → folder `UD-IQ4_XS` → download both `.gguf` files into one folder.
- Or with the Hugging Face CLI (`pip install -U huggingface_hub`):
  ```
  hf download unsloth/Qwen4-35B-A3B-GGUF --include "UD-IQ4_XS/*" --local-dir C:\Models\Qwen4-35B-A3B-GGUF
  ```
  (older versions of the CLI: `huggingface-cli download` with the same arguments)

Optional: `mmproj-F16.gguf` (0.9 GB) from the same repository for [image input](#image-input-vision) – put it into
the model folder. Not needed: the separate `MTP/` files (the engine uses the MTP head inside shard 1). unsloth re-published shard 1 with an updated MTP head in December 2026; both the original and
the updated shard 1 work. Put the model on a fast SSD/NVMe drive: about 11 GB of it is read into RAM at every start.

You only select the **folder** (e.g. the downloaded `Qwen4-35B-A3B-GGUF`): the tray finds part 1 of the model in it
or in a subfolder (up to 3 levels deep) and ignores `mmproj-*` / `mtp-*` files.

### Clients

Anything that speaks an **OpenAI-compatible API** (base URL `http://127.0.0.1:8085/v1`, model id
`qwen4-35b-a3b`, any/empty API key). Tested: a coding agent (OpenAI provider, including tool calls,
thinking and KV reuse across steps), curl/Python. The **native Ollama API**
(`/api/chat`, `/api/generate`, `/api/tags`) is **not** supported.

### Requirements

| | |
|---|---|
| Operating system | Windows 10/11 x64 (tested: Windows 11 Pro, build 26300) |
| Driver | AMD graphics driver with HIP 7 runtime (`amdhip64_7.dll` in `C:\Windows\System32`); tested: 32.0.31036.5004 ("AMD Software 26.Q3.1"). The HIP SDK is only needed for building, **not** for running. |
| VRAM | ~21.4 GB at 128K context (measured 21,416 MiB of 24,560 MiB, 3.1 GB free) |
| RAM | ~12 GB for the server (11 GB of embedding tables are loaded into RAM at start); ≥ 32 GB system RAM recommended |
| Disk | model ~30 GB; on slow disks the **first** start after a reboot takes longer (see load time) |
| Other | .NET Framework 4.8 (part of Windows) for the tray app; the Visual C++ runtime is included |

---

## Measured performance

Test system: **RX 7900 XTX** as a **Thunderbolt 3 eGPU** (host link ≈ PCIe 3.0 x4, no ReBAR, no monitor
on the card), Intel i7-11800H, 64 GB RAM, Windows 11 Pro, driver 32.0.31036.5004, engine `fc4e3f3`.
Measured through the OpenAI API (`/v1/chat/completions`), 768 output tokens, one code and one prose prompt each.
Values in tok/s, **code / prose**.

**Desktop** (XTX in a PCIe slot, Ryzen 9 9950X3D, 32 GB DDR5-6000, monitor on the iGPU, driver 32.0.32029.2010,
engine `20c0dba`, 128K, MTP 1): greedy **207–211 / 174–178**, thinking sampling **181–183 / 167–170**,
load time 13–14 s. With the fused hyper-connection mixer (engine `1232ade`, KV q8_0, A/B against the old kernels in
the same binary, 6 runs each): greedy **211 / 181** (+5.2 / +1.7 %), thinking **190 / 174** (+3.9 / +1.7 %).
The tables below are the eGPU numbers.

### Output speed (decode)

| Profile | This engine, MTP 1 | This engine, MTP 2 | llama.cpp (ROCm, MTP 1) for comparison |
|---|---|---|---|
| greedy (temperature 0) | **192–196 / 170–171** | ≈ MTP 1 | 92–93 / 80–82 |
| thinking sampling (temp 1.0, top_p 0.95, top_k 20) | **168–182 / 145–153** | – | 88 / 79 |

- MTP = speculative decoding with the built-in draft head. **MTP 1 is the default** (fastest with
  thinking); MTP 2 is now about as fast as MTP 1 even for greedy code, MTP 3 is slower.
- The MTP acceptance rate (and therefore the speed) depends on the text: code ~65–85 %, prose ~50–60 %.
- Agent workloads (Qwen Code tool call / patch / memory, ~10K-token prompts, thinking sampling):
  176 / 163 / 158 tok/s (median of 5 seeds).
- The engine's own benchmark without HTTP (`qwen4_hip_bench`, measured with engine `cff1f69`): no MTP 134 tok/s,
  MTP 2 code 206–213 tok/s.

### Long context (MTP 1, greedy, "needle in a haystack" found every time)

| Prompt length | Prompt processing | Output | llama.cpp output |
|---|---|---|---|
| ~8K tokens | ~1,700 tok/s | **166 tok/s** | 80 tok/s |
| ~60K tokens | ~1,600 tok/s | **167 tok/s** | 47 tok/s |
| ~122K tokens (128K context) | ~1,550 tok/s | **157 tok/s** | – |
| ~256K tokens (256K context, KV q4_0, desktop) | ~1,420 tok/s | **168 tok/s** | – |

Output speed hardly drops as the context grows (sparse attention). 256K fits on the 24 GB card only with KV cache
q4_0 (all 40 MoE layers stay resident, ~530 MiB VRAM headroom); q8_0 at 256K needs ~840 MiB more and spills.
Short prompts (< 100 tokens) show ~500–750 tok/s prompt rate because fixed costs dominate.
Follow-up requests of an agent whose prompt continues the previous conversation only process the new part
(measured: 72–320 ms instead of 2.8–3.7 s at ~5–7K context).

### Resources

| | measured |
|---|---|
| Load time (model in the Windows file cache) | **~18–20 s** until "ready" |
| Load time, cold from a USB hard disk (~180 MB/s) | ~100–200 s |
| VRAM, 128K context / KV cache q4_0 | 21,416 MiB (all 40 MoE layers resident) |
| Server RAM | 11.4 GB (working set) |
| Server CPU when idle | ~0 % |
| Tray app | 76 MB RAM, ~0 % CPU; no measurable effect on speed |
| Package size | ~1.1 MB without llama.cpp (server 2.7 MB, tray 0.1 MB, without the model); with llama.cpp (Vulkan) ~30 MB |

---

## Package contents

| File | |
|---|---|
| `Tokenkessel.exe` | tray app (start/stop, status dashboard, mini widget, settings) – for normal use |
| `qwen4_hip_server.exe` | the server itself (OpenAI-compatible API) |
| `start-server-console.cmd` / `.ps1` | start the server without the tray in a console window |
| `benchmark.cmd` / `.ps1` | self-test & benchmark: checks system, GPU and answers, measures speed (see below) |
| `qwen4-common.ps1` | helpers for the scripts (model folder, GPU selection) |
| `msvcp140.dll`, `vcruntime140.dll`, `vcruntime140_1.dll` | Microsoft Visual C++ runtime (app-local) |
| `VERSION.txt` | build information (commits, SHA256) |
| `THIRD-PARTY-NOTICES.txt` | licence notices |
| `llama.cpp\` | llama.cpp release (Vulkan build) for other GGUF models, see [Other models with llama.cpp](#other-models-with-llamacpp); the engine also takes its image encoder from it, see [Image input](#image-input-vision) |

## First start

1. Extract the folder to a permanent location (e.g. `C:\Tools\tokenkessel`).
2. Start `Tokenkessel.exe`. The first start creates `run\settings.ini`.
3. Tell the tray where the model is: either put both GGUF files into a `models\` folder next to `Tokenkessel.exe`,
   or open tray menu **"Settings…"**, choose the model **folder** under "Model folder" (the line below shows which
   file was found), "Save", then "Start server".
4. GPU: "Automatic" (default) uses the supported (`gfx1100`) AMD GPU with the most memory – the XTX, also when a
   Ryzen iGPU is present. If none is found (eGPU not plugged in, unsupported card), the tray says so instead of
   starting the server.
5. The tray icon turns amber (loading) and then green (ready).
6. Optional: tray menu **"Self-test & benchmark …"** (or `benchmark.cmd`) checks that everything works and how fast it is.

Nothing else needs to be installed: the AMD graphics driver brings the HIP runtime (`amdhip64_7.dll`), the Visual C++
runtime is included, .NET Framework 4.8 is part of Windows. The HIP SDK is only needed to build the engine.

### Updating from Qwen4Tray

Packages up to `20261222b` were called `qwen4-engine-win-x64-...` and contained `Qwen4Tray.exe`. To update, exit the old
tray, copy the **contents** of the new `tokenkessel\` folder over the old folder (keep `run\`: settings and log stay valid),
start `Tokenkessel.exe`, then delete `Qwen4Tray.exe` and point your shortcuts to the new exe. An existing "Start with
Windows" entry of that folder is taken over at the first start. With a new folder instead, switch "Start with Windows" on
once in the new tray; this also removes the old entry. API URL, model ID, `qwen4_hip_server.exe` and the `qwen4_*` metrics
are unchanged.

## Self-test & benchmark

`benchmark.cmd` (or tray menu **"Self-test & benchmark …"**) takes ~2–3 minutes (`benchmark.cmd -Quick`: ~1 minute)
and uses the running server – or, if none answers, starts a temporary one (port 8099) and stops it afterwards:

1. **System:** Windows, CPU, RAM, HIP runtime, list of AMD GPUs with architecture; the selected GPU must be `gfx1100`.
2. **Server:** load time (temporary server), context, MTP, VRAM.
3. **Answers** (greedy): arithmetic, knowledge, translation, thinking (`reasoning_content` + answer), tool call.
4. **Speed:** code and prose prompt, 768 output tokens each, greedy and thinking sampling (MTP acceptance shown);
   an ~8.5K-token prompt for the prompt processing speed.
5. **Summary** against reference values (RX 7900 XTX in a PCIe slot) and `RESULT: engine works` or the failed checks.

The report is saved as `run\benchmark-<date>.txt` – handy to compare setups or to attach to a bug report.
Results below ~85 % of the reference usually mean: another program uses the GPU, the monitor is connected to the
card, a Thunderbolt eGPU, Windows power-saving, an older driver, or a smaller card (RX 7900 XT/GRE).

## Tray app

- **Language:** German or English – tray menu **"Sprache / Language"** or in the settings; "Automatic" follows the
  Windows display language.
- **Icon colour:** grey = stopped, amber = loading, green = ready, blue = computing, red = error.
- **Status window** (left click, or start `Tokenkessel.exe` again; dark/light theme like Windows):
  - Tiles: output and prompt speed of the last request, MTP acceptance (with average),
    live GPU utilisation of the server, VRAM usage.
  - **History** (5 min / 30 min / 2 h): GPU utilisation (server and other processes), output speed
    per request, VRAM (server/other), generated tokens per minute. Hover over a chart = exact values.
  - **Details** (paths, command line, counters) and **Server output** (log).
- **Mini widget:** small always-on-top window – state, last speed, GPU/VRAM,
  GPU temperature (from the driver, as in Task Manager; blue < 50 °C, yellow 50–84 °C, red ≥ 85 °C), GPU history of the last 3 minutes. Toggle it from the tray menu or the status window; drag it with the mouse
  (snaps to screen edges), double-click = status window, right-click = menu (opacity, hide).
- **Right-click menu:** status, mini widget, start/stop/restart server, MTP 0–3, settings…, language,
  copy API URL, open server log, self-test & benchmark, "Load server on startup", "Start with Windows",
  exit (also stops the server).
- The server runs hidden, exempt from Windows power throttling and at high priority; it is stopped automatically
  when the tray app exits (even if it crashes).
- GPU values come from the Windows performance counters ("GPU Engine"); the first values appear a few
  seconds after the start. The history is kept in memory only.
- Runtime files: `run\settings.ini`, `run\server.log`. The server log has one `[req]` line per finished request:
  client, prompt tokens, how many were reused from the cache (`mode=reuse`) or recomputed (`mode=full`/`cold`),
  prefill and output time and speed, MTP acceptance.

### Settings

Tray menu **"Settings…"** (with a preview of the server command line). If a server parameter changes,
the app asks whether to restart the server.

| Setting | |
|---|---|
| Backend | Qwen4 Engine or llama.cpp (see below); also in the tray menu "Backend" |
| Server program | path ("…" button to browse); each backend has its own program, model folder, model ID and extra arguments |
| Model folder | folder with the GGUF model ("…" button); part 1 is found automatically, a GGUF file path also works |
| GPU | "Automatic" = supported (`gfx1100`) AMD GPU with the most memory, or a fixed HIP device (list with name, memory, architecture); the server is started with `HIP_VISIBLE_DEVICES`. llama.cpp: any GPU; with the Vulkan build the tray passes `--device VulkanN` for the chosen GPU |
| Address / port | `127.0.0.1:8085` (`0.0.0.0` = reachable from the network, **without authentication!**) |
| Model ID | name in the API (default `qwen4-35b-a3b`) |
| Context length | 131072 (128K, default); up to 262144 (llama.cpp: up to 1048576) – more context = more VRAM |
| MTP | 0 = off, 1 = recommended, 2/3 = more draft tokens |
| KV cache, draft vocabulary, VRAM margin | `q4_0` / 49152 / 1024 MiB |
| Reasoning | thinking on by default; keep reasoning of earlier turns (better KV reuse) |
| Image input (vision) | per backend: GPU (VRAM; the CPU if the VRAM is full – default), CPU (RAM, no VRAM) or off; needs a `mmproj-*.gguf` next to the model, see [Image input](#image-input-vision) |
| Default sampling | only used when the client sends none (empty = server default) |
| Extra arguments | further server arguments (`qwen4_hip_server.exe --help` / `llama-server.exe --help`, e.g. a draft model) |
| Tray & display | load server on startup, start with Windows, mini widget + opacity, language (automatic/German/English), theme (automatic/dark/light), unload an Ollama model before starting |

All values are stored in `run\settings.ini` (edit by hand only while the tray is closed).

### Other models with llama.cpp

The engine runs only Qwen4-35B-A3B `UD-IQ4_XS`. For other GGUF models (e.g. new releases the engine doesn't know)
the tray can start `llama-server` from llama.cpp instead, with the same port, API URL, dashboard and mini widget:

1. The package already contains llama.cpp (Vulkan build, ~77 MB) in `llama.cpp\` next to `Tokenkessel.exe`. Recent
   models need a recent release: download `llama-<build>-bin-win-vulkan-x64.zip` from
   `github.com/ggml-org/llama.cpp/releases` and unpack **all** files there (or anywhere and set the path in the settings).
2. Tray menu **"Backend" → "llama.cpp"** (or in the settings), then set the llama.cpp model folder and model ID there.
   Each backend keeps its own program, model, model ID and extra arguments; switching back restarts the engine.
   Draft models (files with `dflash`/`draft` in the name) are skipped when the tray picks the model from a folder.

The tray starts `llama-server -m <model> -c <context> -ngl 999 -fa on -ctk/-ctv <KV format> -np 1 --jinja --metrics`
(+ `--reasoning-budget 0` when thinking is off, + sampling defaults, + `--mmproj <file>` for [images](#image-input-vision)
when a `mmproj-*.gguf` lies next to the model, + extra arguments, e.g. `-md <draft model>` for speculative decoding).
Example Muse Glimmer 1.5 30B (unsloth `UD-Q4_K_XL` + DFlash drafter): extra arguments
`-md "<folder>\dflash-Muse-Glimmer-1.5-30B-Q4_K_M.gguf" --spec-type draft-dflash2`.
Output/prompt speed and draft acceptance per request come from llama-server's timing lines; the VRAM spill warning
works for both backends (for llama-server the tray reads its WDDM budget/usage from outside); MTP, draft vocabulary,
VRAM margin, KV-reuse statistics and the self-test exist only for the engine.

GPU: Vulkan sees every GPU, the Ryzen iGPU included, and would spread the model over all of them. The tray therefore
lists the Vulkan devices (`llama-server --list-devices`) and passes `--device VulkanN` (+ `-devd VulkanN` with a draft
model) for the GPU chosen in the settings; `--device` in the extra arguments overrides this. The Vulkan build also
runs on NVIDIA/Intel GPUs.

**Vulkan or ROCm build?** Measured with Muse Glimmer 1.5 30B on the RX 7900 XTX (llama.cpp b13502, 128K, KV q8_0):

| | Vulkan (in the package) | ROCm 10.0 |
|---|---|---|
| Output, no draft model | 42–43 tok/s | 40–41 tok/s |
| Output with DFlash drafter, code / prose | 79–88 / ~61 tok/s | 75–80 / 51–63 tok/s |
| 40 HumanEval+ tasks end to end | 120 s | 155 s |
| Prompt processing at 6K / 25K / 47K / 98K tokens | 635 / 640 / 605 / 524 tok/s | 943 / 921 / 871 / 773 tok/s |
| Download / unpacked | 31 MB / 77 MB | 460 MB / 2.2 GB (+ 133 MB ROCm libraries) |

The ROCm build reads long prompts ~1/3 faster. To use it, unpack `llama-<build>-bin-win-rocm-<ver>-x64.zip` and add
hipBLAS/rocBLAS, which the release expects but does not ship (without them it silently runs on the CPU: "Available
devices: (none)"): extract `rocm_sdk_libraries` and `rocm_sdk_device_<gfx>` of the same ROCm version (Python wheels
from AMD's ROCm package index) so that `llama.cpp\rocm\bin\` holds `hipblas.dll`, `rocblas.dll`, … and
`llama.cpp\rocm\.kpack\` the kernel pack. The tray puts `rocm\bin` on the server's `PATH` and sets
`HIP_VISIBLE_DEVICES` as for the engine.

### Qwen4 (this engine) vs Muse Glimmer 1.5 30B (llama.cpp)

Measured on the desktop RX 7900 XTX, 128K context, KV cache q8_0, one run each with the sampling of the model cards
(Glimmer always thinks; "low" is its smallest effort). Qwen4: engine `164056f`, MTP 1. Glimmer: unsloth `UD-Q4_K_XL`
+ DFlash drafter (`-md … --spec-type draft-dflash2`), llama.cpp b13502. Scripts: [`bench/quality/`](#quality-benchmarks),
raw results: `logs/quality/`.

| Suite (items, scoring) | Qwen4 | Glimmer 1.5 30B |
|---|---|---|
| HumanEval+ (164, base + plus tests) | thinking off **90.2 %**, low 87.8 %; ~1–2 s/task | low **93.9 %**; 4.4 s/task |
| MMLU-Pro (140 = 10 × 14 categories) | thinking off 82.9 %, low **86.4 %**; ~3 s/question | low **85.7 %**; 5.2 s/question |
| LiveCodeBench v6 (24 = 8 easy/8 medium/8 hard, hidden tests) | high 62.5 %, xhigh **66.7 %** (8/4/4); ~53 s/task | xhigh **83.3 %** (8/7/5); ~114 s/task (median 46 s) |
| Output speed, code / prose (tok/s) | **~200 / ~175** | 79–88 / ~61 with DFlash (Vulkan), ~40 without |
| Prompt processing at ~100K tokens | **~1,550 tok/s** | ~770 (ROCm) / ~520 (Vulkan) tok/s |
| VRAM | ~21 GB | ~18 GB incl. drafter |

Small samples (95 % intervals: LiveCodeBench 47–82 % vs 64–93 %), so read the table as a tendency. Qwen4 hit the
24,576-token limit on 6 of the 24 LiveCodeBench tasks, Glimmer on 3. In short: Qwen4 is the fast everyday and agent
model (2.5–3× faster output, 2× faster prompt processing, KV reuse); Glimmer is the stronger model for hard
algorithmic code and worth the wait there; on knowledge questions both are equal.

### Image input (vision)

Both backends can read images (OCR, screenshots, diagrams, photos) when the model's vision projector
(`mmproj-*.gguf`) lies next to the model – in the model's folder, or one or two folders above it if that folder is
named like the model (unsloth layout). Settings → **Image input**, per backend:

- **GPU (VRAM)** (default): fastest, but the encoder needs VRAM. It only gets what is left after the model has loaded:
  if the VRAM is full, it runs on the CPU instead, so it never slows down text generation. Engine: decided at start
  from the WDDM budget (the server log says why); llama.cpp: if the VRAM overflows in the first minute after loading,
  the tray restarts llama-server once with the encoder on the CPU (remembered until the settings change).
- **CPU (RAM)**: no VRAM; slower per image, text generation is unaffected.
- **Off**.

| Model (backend) | projector | per image (~800×500 px) on the CPU / GPU | VRAM on the GPU |
|---|---|---|---|
| Qwen4-35B-A3B (engine) | `mmproj-F16.gguf` from unsloth/Qwen4-35B-A3B-GGUF | ~1.0–1.4 s / ~0.2 s (first image ~1.2 s) | ~1.0 GB |
| Muse Glimmer 1.5 30B (llama.cpp) | `mmproj-Muse-Glimmer-1.5-30B-Q4_K_M.gguf` from unsloth/Muse-Glimmer-1.5-30B-GGUF | ~9 s / ~3 s | ~1.8 GB |

The engine uses llama.cpp's vision encoder (`mtmd.dll` etc. from the `llama.cpp\` folder of the package; Vulkan on the
GPU) and feeds the image embeddings with Qwen's 2-D position encoding (M-RoPE) into its own kernels. Images are cached
by content: a follow-up question about the same image reuses the KV cache and does not encode it again. At 128K
context with KV cache q8_0 the engine leaves too little VRAM for the encoder (it then runs on the CPU); with q4_0 it
fits. Images are scaled to at most 1024 tokens (~1 megapixel; `--image-max-tokens`). API: OpenAI content parts
`{"type": "image_url", "image_url": {"url": "data:image/png;base64,..."}}` (also `input_image` and Anthropic-style
`image` with `source.data`); only base64 data URLs, no http/file URLs. Without a projector, image requests get
HTTP 400. Server flags: `--mmproj <file>`, `--vision-device cpu|gpu`, `--vision-lib <llama.cpp folder>`.

## API

- Base URL: `http://127.0.0.1:8085/v1`, model id `qwen4-35b-a3b`, any/empty API key.
- OpenAI-compatible: `/v1/chat/completions` (including streaming, tool calls, thinking as `reasoning_content`,
  images as base64 `image_url` parts – see [Image input](#image-input-vision)), `/v1/completions`, `/v1/models`.
- llama.cpp-compatible: `/health`, `/props`, `/metrics` (Prometheus), `/tokenize`, `/detokenize`, `/completion`.
- Thinking on/off per request: `"chat_template_kwargs": {"enable_thinking": true|false}`.
- Recommended sampling (model card): without thinking `temperature 0.7, top_p 0.8, top_k 20, presence_penalty 1.5`;
  with thinking `temperature 1.0, top_p 0.95, top_k 20`.
- Prompts longer than the context are rejected with HTTP 400; the server keeps running.

```bash
curl http://127.0.0.1:8085/v1/chat/completions -H "Content-Type: application/json" -d '{
  "model": "qwen4-35b-a3b",
  "messages": [{"role": "user", "content": "Hello!"}],
  "chat_template_kwargs": {"enable_thinking": false}
}'
```

## Console instead of tray

```
start-server-console.cmd [MTP] [port]      e.g.  start-server-console.cmd 1 8085
```

Uses the model folder, GPU and image-input setting from `run\settings.ini` (if present), else `models\` next to the
script, the AMD GPU with the most memory and image input on the GPU (if a `mmproj-*.gguf` is found). Closing the
window stops the server.

## Notes

- Only ever run **one** server on the GPU (tray, console, llama.cpp/Ollama): there is not enough VRAM for two.
- Start the tray normally (Explorer, Start menu, autostart). If a script or an agent starts it from its own console,
  the tray – and with it the server – ends when that console's process tree ends.
- If something else runs on the card at the same time (games, other AI programs), both get slower;
  the status window shows the GPU load of other processes.
- Licences: the tray, scripts and tools of this repository are Apache-2.0 (`LICENSE`). The engine
  (rdna3-qwen4-opt) comes from an upstream project that has no licence file yet – until it has one, the engine
  binary in the package is for private use only.

---

## Development (project repository)

This section only concerns the source repository, not the zip package.

### Layout

| Path | Contents |
|---|---|
| `src/rdna3-qwen4-opt/` | engine source as a **git submodule**: [fischerf/rdna3-qwen4-opt](https://github.com/fischerf/rdna3-qwen4-opt), branch `windows-port` = upstream [Theblackcat98/rdna3-qwen4-opt](https://github.com/Theblackcat98/rdna3-qwen4-opt) + the Windows port and optimisations |
| `engine-hip/windows/` | `build-engine.ps1`, `start-qwen4-engine.ps1` (console server), `start-engine-server.ps1` + `run-bench.ps1` (measurements), `package-dist.ps1` + `dist-files/` (package, incl. the self-test `benchmark.ps1`) |
| `engine-hip/windows/tray/` | tray app `Tokenkessel.cs` (C# 7.3, .NET Framework 4.8, WinForms) + `build-tray.ps1` |
| `engine-hip/windows/sandbox/` | engine build in Windows Sandbox for hosts without the build tools (`build-engine-sandbox.ps1`) |
| `engine-hip/microbench/` | HIP microbenchmarks (launch/sync latency, small H2D copies, kernel timing) |
| `bench/` | benchmarks and helper scripts (see below) |
| `logs/` | selected measurement logs behind the numbers above (incl. `logs/quality/`, see `logs/README.md`) |
| `run/`, `dist/`, `models/` | tray runtime files, built packages, optional model folder (not in git) |
| `llama.cpp/` | unpacked llama.cpp release (Vulkan build) that `package-dist.ps1` puts into the package (not in git) |

Clone with the engine: `git clone --recurse-submodules https://github.com/fischerf/tokenkessel.git` (or `git submodule update --init` afterwards).

### Build tools

- **AMD HIP SDK for Windows 7.2.3** (`C:\Program Files\AMD\ROCm\`, environment variable `HIP_PATH`; provides clang 21)
- **Visual Studio 2019** (16.11, C++ libraries + Windows SDK 10.0.19041) – clang uses its headers/libs,
  the tray app its C# compiler; the VC++ runtime DLLs for the package come from the VS redist
- **CMake** and **Ninja**, **Python 3** (benchmarks only), **git**
- Without Visual Studio the tray can be built with Mono inside a WSL distribution (`apt install mono-devel`;
  `build-tray.ps1 -WslDistro <name>` runs `build-tray-wsl.sh` there)
- Without HIP SDK / Visual Studio / CMake / Ninja on the host the engine can be built in **Windows Sandbox**
  (Windows 11 24H2+, `wsb.exe`): `engine-hip\windows\sandbox\build-engine-sandbox.ps1 -Cache <folder>` installs
  HIP SDK Core (only `ROCm_SDK_Core.msi` from the AMD installer, no driver), the VS 2019 Build Tools, CMake and Ninja
  into the disposable sandbox and writes the exes to `build-win\`. The installers go into `<folder>\downloads\`
  (list in the script header); the first run (~2.5 h) keeps a snapshot of MSVC + Windows SDK in `<folder>`, later
  runs take ~3-5 min.

### Building

```powershell
# Engine (server, benchmark, tests) -> src\rdna3-qwen4-opt\engine\build-win\
powershell -ExecutionPolicy Bypass -File engine-hip\windows\build-engine.ps1 [-Clean] [-Target qwen4_hip_server]

# Tray app -> engine-hip\windows\tray\bin\Tokenkessel.exe (close the tray first, otherwise the exe is locked)
powershell -ExecutionPolicy Bypass -File engine-hip\windows\tray\build-tray.ps1

# Package -> dist\tokenkessel-win-x64-<date>.zip (close the tray first; -BuildEngine also rebuilds the server)
powershell -ExecutionPolicy Bypass -File engine-hip\windows\package-dist.ps1 [-BuildEngine] [-WslDistro <name>] [-NoLlama]
```

The package contains the server, the tray, the VC++ runtime, the files from `engine-hip\windows\dist-files\`, this README,
a `VERSION.txt` (commits, HIP SDK/driver version, SHA256) and, unless `-NoLlama`, the folder `llama.cpp\` of the repo
(not in git: the unpacked llama.cpp release, see [Other models with llama.cpp](#other-models-with-llamacpp)). `package-dist.ps1` deletes
`dist\tokenkessel\` in the process – if the tray runs from there, back up `run\settings.ini` first.
The package can be built on a host without Visual Studio and HIP SDK: the VC++ runtime DLLs then come from
`System32` (installed VC++ redistributable), the HIP SDK version from `build-win\hip-sdk-version.txt` (written by
`build-engine.ps1`, so copy it along when `build-win\` comes from another machine).

### Tests

```powershell
$env:QWEN4_MODEL = '<model folder>\Qwen4-35B-A3B-UD-IQ4_XS-00001-of-00002.gguf'
src\rdna3-qwen4-opt\engine\build-win\test_kernels.exe      # kernels against a CPU reference
src\rdna3-qwen4-opt\engine\build-win\test_parity.exe       # MTP output identical to T=1
# also: test_tokenizer, test_gguf_vram, test_attn_gdn (incl. the M-RoPE table for images)

# Vision encoder without the engine (CPU, or --gpu = Vulkan): grid, timings, embedding check
src\rdna3-qwen4-opt\engine\build-win\test_vision.exe --mmproj <model folder>\mmproj-F16.gguf -m <shard 1> --vision-lib llama.cpp [--gpu] image.png
```

Before GPU tests, make sure the card is free (no other server, no other GPU programs).

### Benchmarks

```powershell
# Start a server for measurements (port 8086, 64K context, power throttling off, log in logs\win-engine\)
powershell -ExecutionPolicy Bypass -File engine-hip\windows\start-engine-server.ps1 -Mtp 1 -Port 8086

# Speed through the API: code and prose prompt, 768 tokens; profiles greedy | rec | think
python -I bench\bench_server.py 8086 <label> 2 greedy

# Long context / thinking / streaming / needle in a haystack
python -I bench\long_context.py 8086 <label> 8000,32000,60000

# Engine directly, without HTTP (log in logs\win-engine\bench-<label>.log)
powershell -ExecutionPolicy Bypass -File engine-hip\windows\run-bench.ps1 -Label <label> -BenchArgs '--mtp 2 --n-gen 768'
```

For comparable numbers measure greedy (temperature 0) and exempt the server process from Windows power
throttling (`bench\no_throttle.ps1`; the start scripts and the tray do this automatically).
Kernel profile of a decode step: `QWEN4_KPROF=1` + `qwen4_hip_bench --kprof N --mtp k`;
`python -I bench\kprof_floor.py <log>` ranks its kernels against the memory-bandwidth floor.

Prompt-cache reuse in real use: `python -I bench\reuse_stats.py [server.log]` (default: the tray log in
`dist\tokenkessel\run\`) sums the `[req]` lines – prefill time per mode and how much of it a rewindable cache
could have saved. `bench\reuse_log_check.py <port>` exercises the cold / reuse / full paths against a test server.

Without Python on the host: `bench\bench_server.ps1 <port> <label> <runs> greedy|think` and
`bench\long_context.ps1 <port> <label> 8000,32000,60000` are PowerShell ports; both take `-Effort low|…|xhigh` for
models with a `reasoning_effort` template (Glimmer) and show llama.cpp's draft acceptance.

### Quality benchmarks

`bench/quality/` compares models on HumanEval+ (164 tasks), MMLU-Pro (10 per category) and LiveCodeBench v6
(8 easy/8 medium/8 hard), through the OpenAI API of any server (engine or llama-server). Generated code runs in a
sandbox: `sandbox.sh` uses `unshare` (no network), unmounts the Windows drives and drops to user `nobody` – so scoring
runs as root inside a Linux/WSL VM, never on the Windows host.

```bash
# In the VM (Python 3; pyarrow only if MMLU-Pro is converted from parquet): datasets + request files
python3 bench/quality/prep.py <datadir> <requestdir>     # <requestdir>/<model>-<suite>.jsonl
```
```powershell
# On the host, against the running server (resumable; one line per answer with wall time and raw response)
powershell -ExecutionPolicy Bypass -File bench\quality\run_requests.ps1 -Port 8086 -Requests <requestdir>\qwen4-he.jsonl -Out <resultdir>\qwen4-he.jsonl
```
```bash
# In the VM as root: score (code in the sandbox) and summarise all runs as a markdown table
python3 -I bench/quality/score.py <datadir> he <resultdir>/qwen4-he.jsonl <resultdir>/qwen4-he.summary.json
python3 -I bench/quality/report.py <resultdir>
```

`prep.py` writes the sampling of the model cards into the requests (Qwen4 thinking on/off, Glimmer `reasoning_effort`);
edit `body()` for other models. If the Hugging Face datasets server rate-limits the MMLU-Pro download, convert the
test split's parquet to `<datadir>/mmlu_pro_test.jsonl` (one row per line) – `prep.py` uses that file if present.
