# 🗂️ Smart File Organizer

> **AI-powered desktop app to tame your file chaos — locally, privately, offline.**

A cross-platform desktop application built with **.NET 10 + Avalonia** that recursively scans drives, USB sticks, backup folders and home directories — and uses a **local AI model behind an OpenAI-compatible server or [Ollama](https://ollama.com)** to understand, classify and summarize your files without ever sending data to the cloud.

---

## ✨ What it does

_Status checked against the code on 12.11.2026; details and limits in
[status-and-roadmap.md](status-and-roadmap.md)._

| Feature | Status |
|---|---|
| 🔍 Recursive directory scan with smart skip rules | ✅ Done |
| 🧠 3-phase AI analysis pipeline (recon → per-file → directory summary) | ✅ Done |
| 🖼️ Image content analysis (visual AI via multimodal model) | ✅ Done |
| 📄 Document text extraction & classification | ✅ Done |
| 🎬 Video/audio classification by filename & path | ✅ Done |
| 🌲 Interactive folder tree with lazy loading | ✅ Done |
| 📊 File table with category color-coding, confidence & summary | ✅ Done |
| 🗒️ Directory AI summary banner (per-folder insight) | ✅ Done |
| 🧾 Findings and bundles as start view: accept, change, reject, search, quick filters | ✅ Done (24.11.2026) |
| 🔎 Reveal in Explorer (right-click folder) | ✅ Done (Windows only) |
| ✏️ Manual review & category override | ✅ Done |
| ⚙️ Configurable model server, model, timeout, language | ✅ Done |
| 📦 Move/copy confirmed files to target folders | ✅ Done (CLI `sfo plan apply`, GUI plan view since 14.11.2026) |
| 🧹 Trash candidate bulk actions | ✅ Done (GUI plan view: mark clutter for a selection, 14.11.2026) |

---

## 🚀 How it works

Smart File Organizer runs a **3-phase AI pipeline** after scanning your directory:

```
Phase 1 — Directory Verdict
   ↳ For every folder: profile of types, sizes, dates, naming patterns, project/program markers
   ↳ Verdict unit / uniform / mixed / empty / system / dump, with purpose, retention, reason (codes: glossary.md)
   ↳ Clear cases (Git repo, program, empty, skipped, device or profile copy) by rule without a model call
   ↳ A dump (phone, profile, old computer) is no unit: its parts are judged, only its noise is skipped
   ↳ Units and system folders: no file analysis, the folder carries the result
   ↳ Verdict stored in directory_verdicts, pre-assessment in ai_directory_results (phase = 'pre_assessment')

Phase 2 — Per-File Deep Analysis, in stages
   ↳ Uniform folders: a reproducible stratified sample is judged first (at most 15 calls)
   ↳ Sample agrees → the other files inherit category and target (marked 'inherited', confidence ≤ 0.6)
   ↳ Sample disagrees → folder raised to mixed, every file judged on its own
   ↳ Mixed folders: every file judged, plus a keep hint (temporary / worth_keeping)
   ↳ Samples stored in directory_samples
   ↳ Raster images (jpg/png/gif/webp) → visual AI (base64, up to 10 MB)
   ↳ SVG → XML read as text, classified semantically
   ↳ Other image formats (bmp/tiff/heic/raw/ico/…) → metadata only
   ↳ PDF → page 1 rendered to PNG → visual AI
   ↳ DOCX/XLSX/ODT/ODS → ZIP/XML text extraction → semantic classification
   ↳ Text & code files → direct UTF-8 read → semantic classification
   ↳ Videos/audio → filename + path heuristics (no bytes uploaded)
   ↳ Everything else → filename, path, size, date (no bytes uploaded)
   ↳ Returns: category, importance, confidence (0–100%), summary
   ↳ Result stored in ai_results

Phase 3 — Directory Summaries (bottom-up)
   ↳ Mixed folders: the model synthesizes Phase 2 results into one folder description
   ↳ Other folders: summary taken from verdict and sample outcome, no model call
   ↳ Shown as a green banner when you select a folder
   ↳ Result stored in ai_directory_results (phase = 'summary')
```

All AI inference goes to the model server you configure, by default one on your own machine. With a locally served model no data leaves it; a proxy that forwards to a cloud does send file contents there.

---

## 🛠️ Tech Stack

| Layer | Technology |
|---|---|
| UI Framework | [Avalonia UI](https://avaloniaui.net) · .NET 10 |
| MVVM | CommunityToolkit.Mvvm |
| Database | SQLite via Dapper |
| AI Backend | An OpenAI-compatible server such as LiteLLM or llama-server (default since 23.12.2026, [#145](https://github.com/crack666/smart_file_organizer/issues/145)) or [Ollama](https://ollama.com) (`/api/chat`, `Model.Provider` = `ollama`, the default until then); see [cli.md](cli.md#model-connection) |
| Recommended Model | `qwen3.8:27b` (multimodal, `think=false`; best judgements of three models, measured 18.12.2026 in [messungen.md](messungen.md); `gemma4:26b` is about twice as fast) |
| Architecture | Clean Architecture — Domain / Application / Infrastructure / Scanning, with Hosting (core without the GUI), Cli (`sfo`) and Desktop on top ([architecture.md](architecture.md)); checked 21.12.2026 against `SmartFileOrganizer.slnx`, until then this row left out Hosting and Cli |

---

## ⚡ Getting Started

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- A model server with a multimodal model, either
  - an OpenAI-compatible one (LiteLLM, llama-server, vLLM), expected on `http://localhost:4000`, or
  - [Ollama](https://ollama.com) on `http://localhost:11434` with `"Model": { "Provider": "ollama" }` in the settings:
    ```bash
    ollama pull qwen3.8:27b
    ```

### Run

```bash
git clone https://github.com/crack666/smart_file_organizer
cd smart_file_organizer
dotnet run --project src/SmartFileOrganizer.Desktop
```

### Configuration

Settings are stored in `%APPDATA%\SmartFileOrganizer\settings.json` and override `appsettings.json`.
Set `SFO_DB` to use a different database file; `settings.json` is then read from and written next to it
(or set `SFO_SETTINGS` explicitly). Details in [architecture.md](architecture.md#file-locations).

```json
{
  "Model": {
    "BaseUrl": "http://localhost:4000",
    "Model": "qwen3.8:27b"
  },
  "Ollama": {
    "TimeoutSeconds": 180,
    "SummaryLanguage": "Deutsch"
  }
}
```

A key for the server goes into the environment variable `SFO_MODEL_API_KEY`. Settings with an address or model under
`Ollama` and no provider still mean Ollama; all fields are in [cli.md](cli.md#model-connection).

---

## 🗂️ Project Structure

```
src/
├── SmartFileOrganizer.Domain          # Entities, enums, interfaces
├── SmartFileOrganizer.Application     # Use-case services, AI pipeline orchestration
├── SmartFileOrganizer.Infrastructure  # SQLite persistence, model server HTTP client
├── SmartFileOrganizer.Scanning        # Scan engine, heuristics, FileType detection
├── SmartFileOrganizer.Hosting         # Composition root without GUI, default settings
├── SmartFileOrganizer.Desktop         # Avalonia UI, ViewModels, DI wiring
└── SmartFileOrganizer.Cli             # Command line "sfo" (see cli.md)
```

---

## 📂 File Type Support

Every file is analyzed — the approach just varies based on what content can actually be extracted.

### Raster Images — visual AI analysis

Sent to the vision model as a base64-encoded attachment.

| Extensions | Treatment |
|---|---|
| `.jpg` `.jpeg` `.png` `.gif` `.webp` | Full visual analysis (up to `MaxImageUploadBytes`, default 10 MB) |

If the file exceeds the size limit or cannot be read (e.g. corrupt checksum), classification falls back to filename + metadata only.

### Vector & Structured Images — text analysis

Vision models cannot decode these formats. The file content is read as text and sent as context instead.

| Extension | Treatment |
|---|---|
| `.svg` | XML source read as text (truncated at 4 KB), classified semantically |

### Other Image Formats — metadata only

These formats are not natively decodable by Ollama vision models (raw sensor data, legacy formats, icons).

| Extensions | Treatment |
|---|---|
| `.bmp` `.tiff` `.tif` `.heic` `.heif` `.raw` `.cr2` `.nef` `.arw` `.ico` | Filename, path, size, and modification date only |

### Documents — text extraction + semantic analysis

| Extensions | Treatment |
|---|---|
| `.pdf` | Page 1 rendered to PNG via PDFium → visual AI |
| `.docx` | `word/document.xml` extracted from ZIP, paragraphs sent as text |
| `.xlsx` | Shared strings + all worksheet cells extracted from ZIP, sent as text |
| `.odt` | `content.xml` extracted from ZIP, paragraph/heading nodes sent as text |
| `.ods` | `content.xml` extracted from ZIP, table-row/cell nodes sent as text (preview) |
| `.txt` `.md` `.csv` `.json` `.xml` `.html` `.htm` `.yaml` `.yml` `.ini` `.cfg` `.sql` `.log` | Read directly as UTF-8 text (truncated at 12 000 chars) |
| `.cs` `.js` `.ts` `.tsx` `.jsx` `.py` `.css` `.ps1` `.sh` `.bat` | Read as source code text |

### Videos — metadata only

Uploading video bytes would be impractical. Classification is based entirely on filename and directory path.

| Extensions | Treatment |
|---|---|
| `.mp4` `.mkv` `.avi` `.mov` `.wmv` `.flv` `.webm` `.m4v` + others | Filename + directory path heuristics |

`.ts` counts as source code (the file type comes from the extension alone, and it cannot tell
TypeScript from an MPEG transport stream); the preview of the GUI shows a `.ts` that is not text
as a video.

### Audio — metadata only

| Extensions | Treatment |
|---|---|
| `.mp3` `.flac` `.wav` `.aac` `.ogg` `.m4a` `.opus` + others | Filename + directory path heuristics |

### Archives & Installers — metadata only

Archive contents are not unpacked. Classification is based on the archive name, path, and size.

| Extensions | Treatment |
|---|---|
| `.zip` `.7z` `.rar` `.tar` `.gz` `.bz2` `.xz` `.dmg` `.iso` + others | Filename, path, size |

### Everything Else — metadata only

Any file type not covered above is still classified — the AI uses filename, extension, directory path, and size as signals. No bytes are ever uploaded for unknown formats.

---

## 🧠 AI Categories

Files are classified into one of:

`Photo` · `DocumentScan` · `Screenshot` · `Video` · `Audio` · `Document` · `Invoice` · `PersonalDocument` · `Letter` · `Archive` · `Code` · `SoftwareInstaller` · `SystemFile` · `TrashCandidate` · `ReviewNeeded` · `Unknown`

Each result also includes an **importance rating** (`Low / Medium / High / Critical`) and a **confidence score**.

---

## 🏗️ Roadmap

Open work is tracked as issues in the milestones:
https://github.com/crack666/smart_file_organizer/milestones

---

## 📚 Internal Documentation

| Doc | Purpose |
|---|---|
| [status-and-roadmap.md](status-and-roadmap.md) | What exists (dated), known limits, operating notes, traps |
| [architecture.md](architecture.md) | Layer structure, runtime flows, DB schema |
| [scan-rules.md](scan-rules.md) | Rule files (profiles): which folders a scan enters, records shallow or skips, and why |
| [library-review.md](library-review.md) | Judging a library by its structure: dumps, finding kinds and thresholds, word file, model questions, target file |
| [library-match.md](library-match.md) | Placing into a library: target map, match signals and certainty, weak places, new folder names, patterns file, settings |
| [agent-guide.md](agent-guide.md) | For a model that drives `sfo` for a person: the whole way from the scan to a plan to decide on, and what happens after the yes. The same text as a skill: [`.claude/skills/sfo-tidy-drive`](../.claude/skills/sfo-tidy-drive/SKILL.md) |
| [controller-guide.md](controller-guide.md) | Deciding targets as a controlling model: candidates, looking at folders, recording decisions, the rules where the local model failed |
| [evaluation.md](evaluation.md) | Measuring verdicts, categories and markers: test corpus, truth file, test cases from corrections, comparing runs |
| [messungen.md](messungen.md) | Measurement series on the target machine: throughput and scores per parallelism and model, each with date |
| [glossary.md](glossary.md) | Every fixed code in database, JSON, CLI and prompts, with its meaning |
| [data-format.md](data-format.md) | The open exchange format: export and import as JSON lines, the schemas under `schemas/`, the answer schemas of the model, the views `v_files` and `v_directories` |
| [move-notice.md](move-notice.md) | The move notice `sfo plan apply` leaves in emptied source folders: name, text format, how it is written and read |
| [engineering-decisions.md](engineering-decisions.md) | Library choices, trade-offs, lessons learned |
| [code-guidelines.md](code-guidelines.md) | Repo-specific conventions and rules |
| [product-overview.md](product-overview.md) | Vision, use cases, non-goals |

---

## 📄 License

MIT
