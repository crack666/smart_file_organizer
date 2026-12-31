# Architecture

## Solution structure

The repository is intentionally split into focused layers.

- `src/SmartFileOrganizer.Domain`
  - domain models, enums, and core interfaces
- `src/SmartFileOrganizer.Application`
  - orchestration services and use-case oriented business logic
  - `Evaluation/`: truth files, scoring against them (`CorpusEvaluator`), test cases from corrections (`EvalCaseService`), stored runs and comparison (`EvalRunService`), scripted answers instead of Ollama; see [evaluation.md](evaluation.md)
  - `Bundles/`: the bundle builder (`BundleBuilder`, `EventGrouper`, `FileNameDates`) and its shipped `bundle-patterns.json` (embedded); see [bundles.md](bundles.md)
- `src/SmartFileOrganizer.Infrastructure`
  - persistence and schema migrations, filesystem access, HTTP integration of the model server (OpenAI-compatible by default, or Ollama)
  - `Content/`: UI-free file evidence extraction (`FileContentExtractor`), metadata readers (`MediaMetadataReader`, `AudioMetadataReader`, `OfficePropertiesReader`, `ArchiveListingReader`, `FileSignature`), optional video frames (`VideoFrameExtractor`), the model input builder (`AiClassificationInputPreparer`) and the checksums for the library comparison (`ContentHasher`)
  - `Evaluation/`: generator of the small evaluation corpus (`SmallCorpusGenerator`) with minimal PNG and PDF writers
- `src/SmartFileOrganizer.Scanning`
  - scan engine, heuristics, file type detection
  - `Rules/`: scan rule files (`ScanRulesFile`, `ScanRuleSet`) and the shipped `default-rules.json` (embedded); format in [scan-rules.md](scan-rules.md)
- `src/SmartFileOrganizer.Hosting`
  - composition root for everything except the GUI; no Avalonia reference
  - resolves database and settings paths, ships the default `appsettings.json`
- `src/SmartFileOrganizer.Desktop`
  - Avalonia UI, MVVM view models, GUI-only services (preview bitmap adapter, `IShellLauncher` for open and reveal)
  - `ServiceConfigurator.Build(configure, overrides)` takes host options and service overrides, so tests compose the GUI on a temp database
  - the plan view (`PlanViewModel`) has no file logic of its own: it reads and changes plans through `PlanService` and runs them through `PlanExecutor`, the same calls as `sfo plan`
- `src/SmartFileOrganizer.Cli`
  - command line `sfo` on top of the Hosting project; commands and the JSON contract are described in [cli.md](cli.md)
- `tests/*`
  - unit and integration-style validation for the core logic
  - `SmartFileOrganizer.Hosting.Tests` references only the Hosting project and proves the core runs without the GUI
  - `SmartFileOrganizer.Cli.Tests` runs `sfo` in-process against a temp folder and database
  - `SmartFileOrganizer.Desktop.Tests` makes a plan through `sfo` in-process and drives the plan view model and, Avalonia headless, the main window; `SFO_SCREENSHOT_DIR` saves the rendered frames

## Design intent

The UI must not own scanning, SQL generation, or the HTTP logic of the model server. Those responsibilities live behind services and repositories so they remain testable and replaceable.

Everything except views, view models and bitmap conversion must run without Avalonia, so that a CLI or a test can scan and analyse with the same code the GUI uses.

## Composition (Hosting)

`services.AddSmartFileOrganizerCore(configure?)` registers configuration, repositories, scanning, the model client, evidence extraction, `OllamaSettingsService` and all application services. After building the provider, call `provider.InitializeSmartFileOrganizerDatabaseAsync()` (creates the file if needed and applies pending migrations).

The caller adds its own logging providers. To substitute a service (for example a fake `IOllamaService` in tests), register it after `AddSmartFileOrganizerCore`.

The desktop `ServiceConfigurator` calls the same method and only adds console/debug logging, `FilePreviewService` and the view models.

The CLI calls it once per invocation with `ReloadSettingsOnChange = false`, the `--db` option as `DatabasePath`, and a logging provider that writes to stderr only.

### Event-driven vs. awaited runs

The GUI starts work in the background and follows it through events: `ScanJobService.StartAsync` (`JobStateChanged`) and `AiClassificationCoordinator.StartOrResumeAsync` (`StateChanged`, with pause and resume). Hosts without an event loop await the same work instead:

- `ScanJobService.RunAsync(jobId, progress, ct)` returns the persisted job; the overload with `ScanRulesProfile rules` first switches the job to other scan rules (reopening a finished job). Cancelling stores the job as `Paused`, so it can be resumed, and throws `OperationCanceledException`.
- `AiClassificationCoordinator.RunAsync(jobId, phases, progress, ct)` runs the selected `AiPhases` and returns one result per phase; `OllamaAvailable = false` means nothing ran. Both paths share the phase loop.
- `JobStatusService.GetAsync(jobId)` returns the job with counters per phase and recent errors (`IJobStatisticsRepository`).

### File locations

Resolved once by `SmartFileOrganizerPaths.Resolve` and registered as `SmartFileOrganizerPaths`:

| | First match wins |
|---|---|
| Database | `SmartFileOrganizerHostOptions.DatabasePath` → `SFO_DB` → `<AppData>/SmartFileOrganizer/data.db` |
| User settings | `SmartFileOrganizerHostOptions.SettingsPath` → `SFO_SETTINGS` → `settings.json` next to the database if the database was redirected → `<AppData>/SmartFileOrganizer/settings.json` |

The patterns files of `sfo library show|match` go to `library-patterns/` next to the database unless `LibraryMatch:PatternsDirectory` is set.

`<AppData>` is `Environment.SpecialFolder.ApplicationData`. Settings follow a redirected database so that a scratch or test database never reads or overwrites the user's real settings.

Other options: `AppSettingsDirectory` (where the shipped `appsettings.json` defaults are read from; default: application base directory) and `ReloadSettingsOnChange` (default `true`).

## Runtime flow

## Scan flow

1. user selects a root folder in the desktop UI
2. `MainViewModel` creates a scan job through `ScanJobService`
3. `ScanJobService` starts `IScanEngine`
4. `ScanEngine` builds a `HeuristicsEngine` from the rules stored at the job (the shipped rules if none), walks directories iteratively, decides each one with its reason (`dir_reason`), and writes batches to SQLite. On resume, directories stored as skipped or shallow are re-evaluated with the current rules (see [scan-rules.md](scan-rules.md))
   - each directory is listed through `IFileSystemAccessor.ListFiles`/`ListDirectories`, which throw on access or I/O errors; such a directory is stored with `dir_status = Error` and the message in `dir_reason`, and counted in the job's `error_count`, instead of looking empty; the cause code is in `scan_error_cause`
   - before a directory is read, `IFileSystemAccessor.GetLink` tells whether it is a link (junction, symbolic link, mount point); a link is stored with `dir_status = Link`, `link_kind` and `link_target` and not entered unless a `follow_link` rule allows it, and a file that is a link goes to `file_links` instead of `file_nodes` ([scan-rules.md](scan-rules.md#links-and-read-errors))
   - `IFileSystemAccessor.GetFileSize` throws for an unreadable file; the row keeps `scan_error_cause` and `scan_error`
   - at the end the job counters are recounted from the stored rows, so found and processed agree
   - `IFileSystemAccessor.SameFile` answers `same`, `different` or `unknown` for two paths by volume and file id (Windows `GetFileInformationByHandleEx`, Linux `stat`); it is the check "source and target are not the same file" for the execution of a plan (https://github.com/crack666/smart_file_organizer/issues/12)
5. progress events flow back into the UI
6. tree and file views query persisted state from repositories/services

## Browse flow

1. user selects a directory in the tree
2. `FolderTreeViewModel` raises a selection event
3. `MainViewModel` loads files for that directory through `FileQueryService`
4. `FileTableViewModel` exposes rows for the grid
5. selected file details are loaded through `FileQueryService`
6. `FileDetailViewModel` maps metadata and asks `FilePreviewService` for preview content

A finished source job opens with its findings instead (since 24.11.2026,
[#27](https://github.com/crack666/smart_file_organizer/issues/27)): `FindingsViewModel` computes them with
`FindingService.ComputeAsync` off the UI thread and records a decision with `FindingService.RecordAsync`, which does not
compute the job again (the CLI's `DecideAsync` does, and then records the same way). A changed target does: it goes
through `FindingPlacementService` and changes action, certainty and rank. A search (`JobSearchService`, one pass over
the files of the job) filters the findings by their file ids and fills the file table with its hits; the summary of a
file whose content may not be shown is not searched.

## Preview flow

`FileContentExtractor` (Infrastructure) reads the content once, without UI types; `FilePreviewService` (Desktop) only decodes the returned image bytes into Avalonia bitmaps and makes the filmstrip of a video. Preview and model input therefore come from the same code.

Which reader runs is decided by `PreviewFormats.Decide` (since 16.11.2026,
[#109](https://github.com/crack666/smart_file_organizer/issues/109)): the format the first bytes show
(`FileSignature`, the code behind the fact `detected_format`) where it decides, else a complete extension list. A
decodable image format wins over the extension; a ZIP or OLE container goes by its extension (a `.docx` is a ZIP).
Until then the scan type of the extension and a short list decided, so `.jfif` (no image type), `.doc` (no reader),
`.rtf`, `.odp`, `.docm`/`.xlsm`/`.pptm` and archives got the line "No built-in preview for this file type yet".

| Format | Preview | Needs |
|---|---|---|
| JPEG (`.jpg` `.jpeg` `.jpe` `.jfif`), PNG, GIF (first frame), BMP, WebP, ICO | the image | nothing |
| TIFF, HEIC/HEIF, AVIF, camera raw (`.cr2` `.nef` `.arw` `.dng` …), PSD | hint "Kein Bild: … kann die Vorschau nicht zeichnen" and "Öffnen" | the default program |
| PDF | page 1 rendered | PDFium (Docnet.Core, shipped) |
| `.docx` `.docm` `.xlsx` `.xlsm` `.pptx` `.pptm` `.odt` `.ods` `.odp` | text from the package XML | nothing |
| `.doc` `.dot` (Word 97-2003) | text from the piece table (`LegacyWordReader`), no pictures or layout; encrypted or damaged: hint | nothing; files up to 64 MB |
| `.xls` `.ppt` `.pps` `.msg` (other legacy Office) | hint "altes Office-Format … wird nicht gelesen" and "Öffnen" | the default program |
| `.rtf` (and RTF saved as `.doc`) | text without control words (`RtfText`) | nothing |
| text: `.txt` `.text` `.md` `.nfo` `.log` `.csv` `.tsv` `.json` `.xml` `.ini` `.toml` `.srt` `.vtt` `.svg` source code … and any file whose first bytes are text | the first 12,000 characters | nothing |
| ZIP, RAR, 7z, TAR (`.zip` `.cbz` `.rar` `.7z` `.tar`) | the names and sizes of the first 200 entries, nothing unpacked | nothing (SharpCompress, shipped) |
| `.gz` `.tgz` `.bz2` `.xz` | hint: the contents exist only after unpacking | – |
| video | filmstrip of up to 9 pictures with time marks, kind and origin from the facts, "Abspielen" | `ffmpeg` on the PATH for the pictures; without it a hint and "Abspielen" |
| audio | duration and tags from the facts, "Abspielen" | the default program |
| anything else | hint "Keine Vorschau für …" and "Öffnen" | the default program for content, the folder for the rest (below) |

"Öffnen", a double click and "Abspielen" start a program only for a fixed list of content formats
(`ShellLauncher.IsSafeToOpen`, since 23.12.2026): pictures, films, sound, documents, plain data, archives. Everything
else (programs, scripts, links, web pages, disk images, unknown formats) is only marked in its folder, and the status
line says so; the files come from old media. Until then every file went to the shell, which starts a program.

A file with an access-data marker shows no preview and no excerpt at all (the rule of `Sensitive:Disclosure`).

The filmstrip (`FilePreviewService.FilmstripPositions`): the running time is split into equal parts, at most nine and
one per second for a short video, and one picture 320 px wide is taken in the middle of each by `ffmpeg`, in the
background; choosing another row cancels it. The pictures are kept per file (path, size, time of change) under
`<temp>/SmartFileOrganizer/preview-cache/filmstrip/`, at most 300 strips, never beside the file or in a library.

## Comparison flow (source against library)

Issue: https://github.com/crack666/smart_file_organizer/issues/24

A scan job has a role (`ScanJob.Role`, column `scan_jobs.role`): `source`, a medium to clean up, or `library`, the user's organised archive (a NAS, a folder on disk). The role is set by `ScanJobService.CreateJobAsync(root, role)` and never changes. A `library` is only scanned and read for checksums; it is never changed and never analysed by a model.

`ContentComparisonService.CompareAsync(sourceJobId, againstJobId?, progress, ct)` (Application):

1. Checks both jobs (exist, roles, `completed`, root reachable); otherwise `ComparisonException`.
2. Loads the source files and only those library files that share a size or a name with a source file (`IContentComparisonRepository`, indexes on `file_nodes(job_id, size)` and `(job_id, name)`).
3. Stats every source file again; one that is gone or changed size since its scan is `error`.
4. Per size, reads the sample checksum of the library candidates once (`ContentHasher.SampleRanges`: size, first and last 64 KiB, six places of 4 KiB in between at offsets that follow from the size; files up to 128 KiB whole; until https://github.com/crack666/smart_file_organizer/issues/87 head and tail only); per source file compares the sample, then the full checksum (`IContentHasher`, implemented by `Infrastructure/Content/ContentHasher`: SHA-256, files opened read-only and shared). Equal full checksums of both files: `backed_up`, stored with the shared checksum (`match_hash`) and when it was computed from the files (`match_verified_at`, the older of the two). A later deletion step must re-read both files and compare with `match_hash` before it deletes anything. An unreadable candidate that could still hold the content: `error`. Otherwise same name in a folder of the same name: `differs`; else `new`.
5. Groups source files with equal full checksums into duplicate groups.
6. Stores checksums in `content_fingerprints` (by path, reused while size and modification time match, flushed every 256 entries and on cancel) and the result in `comparisons`/`comparison_files`, replacing an earlier result for the same pair.

`ContentComparisonService.GetStoredAsync(sourceJobId, againstJobId)` reads a stored result back, with duplicate groups, per-directory counts (`SummarizeDirectories`, recursive) and errors (file errors plus directories the scans could not read). Later steps (target suggestions, findings) read the comparison through this method.

**Several libraries** (https://github.com/crack666/smart_file_organizer/issues/74). `CompareWithLibrariesAsync(sourceJobId, againstJobIds, ...)` checks every job first, then runs the steps above once per library; each pair is stored as before, and the comparisons of one run share `comparisons.run_id` (migration 21; a comparison stored before is its own run). `LibraryComparisonSet` reads a set back, either the libraries named or, without ids, the newest run (`IContentComparisonRepository.GetLatestLibraryRunAsync`), and joins the rows per file: `backed_up` in any library, else `error`, else `differs`, else `new`; `FileComparison.MatchJobId` names the library of the match. `BackedUpSkipService` (`sfo analyze --against`), `FindingService` and `LibraryTargetService.MatchAsync` read the comparison only through this set.

## Duplicate flow (whole holding)

Issue: https://github.com/crack666/smart_file_organizer/issues/87. Command: [cli.md, `sfo duplicates`](cli.md#sfo-duplicates-job-job-);
codes: [glossary.md, Duplicates](glossary.md#duplicates).

The comparison above finds a source's files in a library and duplicates within the source; it hashes library files
only where their size matches a source file. `DuplicateService.ReportAsync(jobIds, options, progress, ct)`
(Application/Duplicates) reports redundancy over any set of jobs of any role: within a library, over several library
roots, the same file on several sources, and whether a library holds it too. It reads only, stores only checksums
and changes no file.

1. Checks every job (exists, `completed`, root reachable; `ComparisonException`, as the comparison) before any file is
   read.
2. Stage 1, size: `IDuplicateRepository.GetSizeCandidatesAsync` (`Infrastructure/Persistence/DuplicateRepository`)
   returns the files of at least `--min-size` bytes whose size occurs more than once among the jobs (index
   `file_nodes(job_id, size)`). Files below folders a scan skipped by rule are left out; a path two jobs share is one
   file (the first job named keeps it), so a library root scanned inside another is no copy of itself.
3. Stage 2, sample checksum per size group (`IContentHasher.ComputeSampleAsync`, the stage 2 of the comparison too).
   A file gone or changed since its scan is an error and in no group.
4. Stage 3: with `Verify`, the full SHA-256 of every file of a group that still agrees; groups split by it and are
   `certain`. Without it a group whose files all have a full checksum already (small files, an earlier comparison)
   is split the same way without reading; any other group is `likely`.
5. Checksums go through `FingerprintResolver` (shared with `ContentComparisonService`) to `content_fingerprints`,
   flushed every 256 entries and on cancel, so a run cut off continues and a second run without changes reads
   nothing. The resolver counts files and bytes read.
6. Folders: per folder the files at or below it (`GetFolderFileCountsAsync`, rolled up to the job root) and the groups
   with a file there. The parents of each group's copies are a candidate set; a folder stays in it while it has at
   least `FolderMinFiles` (2) files and at least `FolderCopyMinShare` (0.5) of them have a copy in another folder of
   the set (the rule of the `duplicate` finding for wholes); the set is lifted to the parents while they qualify too,
   so the topmost copies are reported. A set inside a larger one is dropped. File groups whose copies all lie in one
   set, in at least two of its folders, become part of that folder group.
7. Advice (`DuplicateService.AdviceFor`): `likely` is `verify_first`; all copies in libraries `library_only` (nothing is
   proposed inside a library); a library and sources `source_copies_held` (a folder of which the library lacks a file: `source_copies_partly_held`); sources only `no_library_copy`. Paths in
   `Plan:ManagedAreas` are marked `managed`.

`DuplicatesCommand` adds the markers of marked files (`JobReadService.GetMarkedFilesAsync`); a group with a marked file
shows no checksum. The comparison's results do not change through this: its stage 2 reads the same sample, and only
equal full checksums make `backed_up`.

## Content store

Issue: https://github.com/crack666/smart_file_organizer/issues/38. Commands: [cli.md, Content store](cli.md#content-store);
origin code `reused`: [glossary.md](glossary.md#origin-of-a-file-result-resultorigin).

An assessment belongs to the content of a file, not to its path. Whoever goes through several old disks one after the
other, renames files or scans anew should not pay the model for the same content twice. `ContentStoreService`
(Application) keeps what the model said about a content in `content_assessments` and what a person corrected in
`content_corrections`; both tables name no job, file or path and outlive every job.

**Key.** The content is its full SHA-256 and its size (`ContentKey`); the sample checksum alone is never enough. The checksum
comes from `content_fingerprints` while size and modification time of the path match, otherwise `IContentHasher`
reads the file and the fingerprint is stored (shared with the comparison). An entry is taken over only when the model
and the prompt version are the same (`IOllamaService.AssessmentIdentity`): `OllamaService.ClassificationPromptVersion`
hashes the classification prompt itself (system prompt, language, the messages for a fixed sample with and without
keep hint and context, every answer schema), so a changed prompt is a new version without anyone raising a number, and
older entries stay but are no longer taken over. Whether the keep hint was asked is part of the key, because it changes
the prompt. Scripted answers (`sfo eval --stub`) have no identity and use no store; `sfo eval` with a model passes
`reuse: false`, because an evaluation has to measure the model and not an answer kept from an earlier run.

**Phase 2.** The producer reads the content key with the other IO, for every file that has no rule result. The worker
then (`ClassificationService.CompleteAsync`):

1. carries a person's correction of the content over to the file, as a `user_overrides` row with origin `reused` and no
   target, unless the file has a correction of its own; this also spares the second check;
2. takes over a current entry instead of calling the model: category, importance, confidence, certainty, the
   one-sentence summary, the keep hint, the markers the model found and the description of stage 1, origin `reused`,
   `model_used` the model of the entry, no raw answer and no target. The rules of this place run on it as on every
   answer (name markers of the file, archive content, the sensitive review rule), and the facts are stored through
   `FactsToStore` as for a model answer, so a copy marked by its name gets no description;
3. after a model call, keeps the answer (`ContentStoreService.MayKeep`) when it has no error, came from the model of the
   identity, was not shaped by a second call (that call sees the folder verdict and the neighbours, which belong to the
   place; a `rule_wins` check is fine) and the file is not marked by a rule (a marked file is never described, so the
   entry would lack what a copy needs). Markers the model found are kept with the entry, its description is not.

Never taken over, because it depends on where the file lies: folder verdict, sample, findings, target and decision.
A focused rescan judges anew without asking the store and replaces the entry with the new answer. A correction made
through `ReviewService` is kept for the content (category and note, not the target); resetting the review withdraws it
for the content too, files that already got it keep their row.

`sfo status` counts `reused` apart from `by_model`; the rate per minute counts model calls only.

## Bundle flow

Issue: https://github.com/crack666/smart_file_organizer/issues/39; rules and thresholds in [bundles.md](bundles.md).

`BundleService.BuildAsync(jobId, options?, ct)` (Application) needs a `completed` job. It reads the directories and
files through `IJobReadRepository`, capture date, device and image origin through `ICaptureInfoSource`
(`FileFactCaptureInfoSource` reads the `taken_at`, `device` and `image_origin` rows of `file_facts`), and runs
`BundleBuilder` in memory: dumps by `DumpSignature` (outermost match wins), their parts by `keep_parts` and
`noise_paths`, named folders by `IsGenericName`, events by `EventGrouper`. `IBundleRepository.ReplaceAsync` stores
the tree in one transaction. `ListAsync` and `GetAsync` add, when read, the marked files per bundle
(`SensitiveOutputGuard.GetMatch`, rolled up along `parent_bundle_id`) and the comparison states of the newest
`sfo compare` run over all of its libraries (`LibraryComparisonSet`: a file is backed up as soon as one holds it; until
https://github.com/crack666/smart_file_organizer/issues/83 only the newest single comparison counted). `JobReadService.ListFilesAsync` filters by a bundle and its descendants
(`FileListFilter.BundleIds`), so files of a bundle pass the output guard like every other listing.

## Findings flow

Issue: https://github.com/crack666/smart_file_organizer/issues/26. Command: [cli.md, `sfo findings`](cli.md#sfo-findings-job);
codes: [glossary.md, Findings](glossary.md#findings).

A job ends in a short list of hints. `FindingService` (Application/Findings) computes them every time they are
read, from what earlier steps stored: scan rows and rule markers, analysis results and folder verdicts (with
`escalated_from`), bundles, the comparisons with and without a library, and the library map. It calls no model,
opens no scanned file and changes nothing on disk. Only decisions are stored (`finding_decisions`, step 14).

| Step | What it gives the findings | Without it |
|---|---|---|
| `sfo scan` | files, folders, rule markers, skipped folders | nothing to find |
| `sfo analyze` | category, keep hint, certainty per file; verdict and retention per folder; model markers | worth rests on bundles, names and file types, never above `likely` |
| `sfo bundles build` | device copies with worth-keeping and noise parts, program folders, named folders, loose photos | files summarized per folder; app data and program folders not recognised |
| `sfo compare --against <library>` | which content is in the library; duplicate groups | `not_backed_up` not computed; `in_noise` does not leave out backed-up files |
| `sfo compare` | duplicate groups | `duplicate` not computed |
| library map | a place for `misplaced` files | no place proposed |

The result carries `coverage` per kind (`complete`, `partial`, `not_computed` with a note) and `missing_steps`.

**Worth of a file** (`DecisionRules.ValueOf`, on top of `FindingRules.ValueOf`; the same worth `sfo decide`
stores, see [Decision flow](#decision-flow)). A human override is certain. An analysis result counts with its
certainty (older rows: `likely` from confidence 0.8, else `uncertain`): keep hint `worth_keeping` keeps,
`temporary` drops; photo, video, document scan, document, invoice, personal document and letter are kept unless
importance is low; screenshot, audio, archive and code only with importance high or critical; trash candidate,
installer and system file are disposable. `review_needed` or `unknown` counts as keep (`review`) only for
pictures, videos, documents and audio and never among noise: "look at it" is no sign of worth (a trial on a
generated user profile had a hundred database files the rules sent to review fill a finding). Inside a folder judged `unit` only a judgement of the file itself (person, agent, model, rule, confirmed sample)
counts: where it lies is no reason to keep the sounds of a program on a desktop. Without a result
programs and fonts are disposable; among noise and in a system place (verdict rule `system-place`: account pictures of
Windows, samples of applications, packages; not the public desktop, which people use too; since 25.11.2026, https://github.com/crack666/smart_file_organizer/issues/124,
before that they counted by their file type) only camera photos and personal documents (office files and PDFs
not named readme, license, manual and the like) count, as `uncertain`; elsewhere folder retention, then the
bundle decide, never above `likely`.

**Noise** is the noise part of a device copy (`dump_noise`), a program folder (a software copy recognised by
programs and libraries alone), or, outside named folders and worth-keeping parts, a folder judged `mixed` (not
raised from `uniform` by a sample) or `disposable`. A folder judged `mixed` that holds a folder judged `unit` or
`system`, or a program folder, is noise even inside the kept part of a device copy (a desktop with unpacked tools).

| Kind | Arises from | Certainty | Action |
|---|---|---|---|
| `not_backed_up` | files worth keeping with comparison state `new` or `differs`, not among noise, not marked | weakest file certainty | `move` |
| `in_noise` | files worth keeping in a noise place; backed-up files left out | weakest file certainty | `move` |
| `misplaced` | a folder judged `uniform` (or raised from it), or without analysis a named folder, with at least 5 pictures, documents or audio files of which 80 % are one group; the not disposable files of another group | weakest file certainty, at most `uncertain` until the target content is checked | `move` with a target, else `leave` |
| `sensitive` | files marked by rule or model; skipped folders marked by name or place | header rule, or rule and model: `certain`; name or folder rule: `likely`; model alone: its certainty | `leave`, single decision |
| `duplicate` | identical files (same full SHA-256) of the source worth keeping, outside every whole, marked files left out; or a whole (topmost folder judged `unit` or `system`, a program folder, app data of a device copy) that exists more than once, when at least half of the smaller one is identical | `certain` | keep one copy, `delete_source` for the others with a library, `leave` without |

A file is in at most one of `not_backed_up`, `in_noise`, `sensitive`. `misplaced` may only rest on a target
whose content was checked (https://github.com/crack666/smart_file_organizer/issues/56). While findings are computed
the rules alone propose a place for `misplaced` groups through `IFindingTargetAdvisor` (`LibraryFindingTargetAdvisor`
wraps `LibraryTargetService.BestPlacesAsync` over every library of the set and keeps the best place of all); such a
target says `content_check: not_checked`. Whatever the advisor returns, `FindingService` keeps a target only when it
lies inside a library root and records that library (`FindingTarget.LibraryJobId`, `LibraryRoot`); without a library
no target exists (https://github.com/crack666/smart_file_organizer/issues/74).

**Target match** (https://github.com/crack666/smart_file_organizer/issues/83). Computing findings calls no model, so
the content check runs as a step of its own: `FindingTargetService` (`sfo findings targets`) hands the files of every
open or accepted `not_backed_up`, `in_noise` and `misplaced` finding to `LibraryTargetService.MatchAsync`
(`LibraryMatchQuery.Files`; a named folder or device copy also gives its path, so it keeps its name), over all
libraries of the comparison, and stores the answer per finding in `finding_targets`: the best existing folder, else a
new folder with a complete name, else why none (`FindingTargetStatus`). Each answer is stored as it comes, so a run
cut off goes on where it stopped. `FindingService` reads the stored match back as long as `input_hash` (the file ids,
their description facts, the library ids) is the finding's own (`Finding.TargetInput`); it sets `Target`,
`TargetStatus` and a `move` action, recomputes the certainty of a `misplaced` finding (`fits` lifts the cap), and drops
a rule target of a `misplaced` finding the match found no fitting folder for. A second run keeps every stored match
whose input is unchanged and asks nothing, unless it may ask the model and the stored match could not. A marked file
never gets a target. The plan reads the target like any other (`FindingTarget.Path`); a folder kept whole whose target
already carries its name goes there itself, not into a folder of its name below it.

**The controller decides** (https://github.com/crack666/smart_file_organizer/issues/95). The local model judged target
folders by general features and named new folders after file names, so since Issue 95 `sfo findings targets` runs the
rules alone unless `--local-model` is given (`FindingTargetQuery.UseModel`). The decision belongs to a controlling
model outside sfo, which sfo never calls ([controller-guide.md](controller-guide.md)):

- `FindingCandidateService` (`sfo findings candidates`) gives the facts: per finding the unit, the description facts
  of its unmarked files and the parts of a mixture, and per part the candidate folders of `LibraryMatcher.Preselect`
  over every library with what they hold (`LibraryTargetService.CandidatesAsync`, `FolderFacts`: counts, period, a few
  file and subfolder names, the stored folder description). No model call; a file marked itself or lying in a marked
  source folder, and a library folder marked, below a marked folder or holding a marked file, give no name and no
  description.
- `LibraryTargetService.FolderAsync` (`sfo library folder`) shows one folder; `DescribeFolderAsync`
  (`sfo library describe`) lets the local model describe only that folder and stores it in `folder_descriptions`.
- `FindingPlacementService` (`sfo findings place`) checks each decision as a plan target is checked (below a library
  root of the comparison, not the root, not in a protected place from `IProtectedPlaces` and `Plan:ProtectedPlaces`,
  valid folder names, existing folder in the scan, new folder not there yet) and stores all
  decisions of a call in one transaction with `FindingTargetRepository.ReplaceAsync`, or none
  (`PlacementRefusedException`, `PlacementProblem`). A part decision starts from the stored split or, without one, from
  the split of the rules now. The row gets `decided_by` `controller`.
- A row with `decided_by` `controller` wins over everything after it: `FindingTargetService` reuses it even with
  `--refresh`, `FindingService` applies it even when `input_hash` changed (with a note), and a `no_target` decision
  keeps the finding out of the plan (`PlanBuilder.TargetOf`). `inbox` is a target like a folder: the inbox folder of the
  library (`LibraryMatchOptions.InboxFolderOf`) with a subfolder named after the place of the source (`InboxNames`: the drive
  label that `sfo places` knows, plus the folder name of the source root below the drive root; the folder name alone
  without a label or with `InboxNameFromPlace` off; Issue 97).

**Overview and room.** Besides the findings, `FindingService` counts the files of the job once
(`FindingOverview`: worth keeping and not backed up, backed up per library, disposable, sensitive) and weighs the
targets per library root (`FindingStorage`): the bytes of the listed findings moving there against the free space of
the root from `IFreeSpaceProbe` (`Infrastructure/FreeSpaceProbe`: `GetDiskFreeSpaceEx` on Windows, `statvfs` through
`DriveInfo` elsewhere, null on any failure, shown as `unknown`). `sensitive` names path, marker and rule
ids, never content; files of `sfo findings show` pass the output guard; no checksum of a marked file is written.

**Summarized, then ranked.** One unit per worth-keeping part of a device copy, device copy without parts, or
named folder; loose files (events, scattered, no bundle) one unit per folder however many events it holds, so
300 loose photos are one finding; noise per noise part or program folder, else per folder; `sensitive` per
folder, inside noise per noise part, with every marker of its files in `markers` (access data first) and a note
counting the files per marker (until 24.11.2026 one finding per folder and marker set, issue 71); `duplicate` per set of folders (`scope: files`) or per set
of copied wholes (`scope: folders`: a tool unpacked twice is one finding, folder against folder; copies within one whole
are none); `misplaced`
per folder and foreign group. `not_backed_up` and `in_noise` split by kind of file (`group`: `documents`, `images`, `videos`, `audio`,
`archives`, `installers`, `other`), so a mixed download folder is one decision per kind with examples, period and size,
and then into a sure part (`certain`, `likely`) and an
unsure part (`uncertain`, `review`). Every sure finding comes before every unsure one; within each by kind
(`not_backed_up`, `in_noise`, `sensitive`, `misplaced`, `duplicate`), certainty, files, bytes, key. The key
(`in_noise-4e1f0a9b2c`) is the kind plus ten hex digits of the SHA-256 of a subject built from relative paths and
codes, so it survives `sfo bundles build` and a rescan of the same tree.

**Decisions.** `accept`, `reject`, `wrong`, `reopen` write or delete one row of `finding_decisions` and change no
file. Rejected and wrong findings are not listed again. A wrong finding also becomes a test case
([evaluation.md](evaluation.md#findings-reported-wrong)). The plan (https://github.com/crack666/smart_file_organizer/issues/11)
reads the accepted findings with the files beside them (`FindingService.ComputeValuesAsync`, see [Plan flow](#plan-flow)):
`Action.Kind` (`PlanActionKind`), `Action.SingleDecision`, `Target` with `ContentCheck`, `FileIds`, `Directories`;
`snapshot_json` keeps what the finding said when accepted. A key that no longer appears rests on changed data.

**Thresholds**, section `Findings`; starting values, not measured ones:

| Setting | Default | Why |
|---|---|---|
| `MinFiles` | 1 | One personal document that is nowhere else is what the person wants to hear about. |
| `MinUncertainFiles` | 1 | Unsure findings are listed last anyway; hiding them would hide the only hint. |
| `MisplacedMinFolderFiles` | 5 | Below five files a folder has no clear purpose to deviate from. |
| `MisplacedDominantShare` | 0.8 | Four of five: a folder that is mostly one thing. |
| `DuplicateMinBytes` | 1 MiB | Smaller groups free nothing worth a decision ... |
| `DuplicateMinFiles` | 10 | ... unless there are many copies. Below both, copies are counted in `below_threshold`. |
| `MaxTargetLookups` | 50 | One rule run per group against the library; the largest groups first. |
| `Examples` | 3 | Enough to check a finding at a glance. |

_Trial, 12.11.2026, built `sfo` of this issue's branch, generated old Windows profile in a temp folder:_ 2,924
files, 2,476 of them app data in `Anwendungsdaten` and `Lokale Einstellungen/Anwendungsdaten` (two browser
profiles, a mail profile, caches, six messenger photos, two personal documents), plus documents, pictures,
desktop and downloads; scripted answers (`sfo eval --stub`), a library with one holiday folder. 11 findings: four
`not_backed_up`, one `in_noise` (9 files in app data), four `sensitive`, one `duplicate`, one unsure `misplaced`.
Before the grouping of sensitive files in noise and the review rule the same tree gave 12, with four sensitive
findings in app data and an unsure `in_noise` of 112 database files. The modern `AppData` is skipped by the
default scan rules and then shows as one skipped folder marked sensitive.

## Decision flow

Issue: https://github.com/crack666/smart_file_organizer/issues/37. Command: [cli.md, `sfo decide`](cli.md#sfo-decide-job);
codes: [glossary.md, Decisions](glossary.md#decisions).

Describing and deciding are two stages. **Stage 1, describing**, is the analysis: rules and the local model, expensive,
once per content. What it finds is stored as results (`ai_results`), folder verdicts and facts with their source
(`file_facts`: `metadata`, `rule`, `model`). **Stage 2, deciding**, is `DecisionService.DecideAsync` (Application/Decisions):
cheap and repeatable, it reads only what stage 1 and the later steps stored and never the scanned file. It has no
model service; a test counts the requests to the model server across two runs with different target structures (none).

1. `FindingService.ComputeValuesAsync` gives every file with its place (bundle, part, folder verdict, noise) and its
   facts, and the findings beside it. The worth is `DecisionRules.ValueOf`: first the rules of the findings (override,
   result, folder retention, bundle, file type), then the facts may keep a file those give up (a paper about the
   person, a picture with people or of an occasion; `likely`, `uncertain` against a disposable result or among noise).
   Findings and decisions therefore rest on one worth.
2. `DecisionRules.Decide` names the inputs (`basis`: key, value, source) by the rule that decided. A marked file
   rests on its marker and rule ids alone (`SensitiveOutputGuard.GetMatch`): kept, never disposable, no target.
3. A kept file gets a target from an `ITargetProposer`. Today that is `TargetStructureProposer` over a target structure
   (`TargetStructureFile`, written by `sfo library propose`): the first target whose `holds` names the file type, its
   pattern filled from the facts; an unfilled placeholder leaves the folder level open and is listed in `unresolved`.
   `TargetRoot.Of` finds the library root the structure lies in (https://github.com/crack666/smart_file_organizer/issues/71):
   its `root` must lie in a library, else the named one, else the only one known; a root outside every library gives no
   target. A library a person chose is stored with the decision (`target_library_job_id`), `target_path` is relative to its
   root. `TargetRoom` weighs what the targets need there against the free space (`IFreeSpaceProbe`).
   The content check of target folders (https://github.com/crack666/smart_file_organizer/issues/56) plugs in as
   another proposer (`DecideOptions.Proposer`); the library match is not part of this stage.
4. `IFileDecisionRepository.ReplaceAsync` stores the decisions of the job in one transaction (`file_decisions`); the
   run reports what changed against the rows it replaced.

A model call over the facts only, for the cases a rule cannot judge, is the next step and not built: stage 2 sees
facts, never content, so it could run outside the machine; the facts of a marked file stay its marker.

## Plan flow

Issue: https://github.com/crack666/smart_file_organizer/issues/11. Commands: [cli.md, Planning](cli.md#planning);
codes: [glossary.md, Plans](glossary.md#plans).

Overview, then recommendation, then decision: the findings give the overview and recommend an action each; a person or
a steering agent accepts findings; `PlanService.CreateAsync` (Application/Plans) turns the accepted ones into actions;
they are changed and confirmed action by action. **The plan executes nothing**: no class here writes, moves or removes a
file. Execution ([Plan execution](#plan-execution), Issue 12) runs the same checks again right before it touches a file.

1. `FindingService.ComputeValuesAsync(job, libraries)` gives the findings with their stored decisions and every file with
   its place (folder verdict) and worth; `LibraryComparisonSet` the joined comparison with the libraries;
   `IFileDecisionRepository` the targets of `sfo decide`.
2. `PlanBuilder.Build` (pure) makes the actions. The files of all accepted findings to move form one pool; the topmost
   folder judged `unit` or `uniform` whose files all lie in the pool (no misplaced file among them) becomes one folder
   action, its name kept at the target; every other file of the pool one file action. Marked files and files a library
   holds (`backed_up`) never enter the pool; the second are counted in the plan notes. Sensitive findings become
   `leave` per file, one by one; duplicates `delete_source` per copy outside the kept folder whose content a library
   holds, with the place in the library as target. A target is the place of the finding in a library
   (`FindingTarget.Path` with `LibraryJobId`), else the relative target of `sfo decide` joined to the root of the bound
   library (`--library`, or the one chosen at `sfo decide`, or the only library); otherwise the action is `leave` with a note.
3. `PlanChecks` (pure) holds the hard rules as `PlanProblem` codes: target below a root of a library of the plan
   (strictly below, after resolving `..`), not in the source job or the action's own source, not in a protected place
   (`IProtectedPlaces`: user profile and system drive on Windows, home and system trees elsewhere, plus
   `Plan:ProtectedPlaces`); no source in any library; no move, quarantine or removal in a managed area
   (`Plan:ManagedAreas`); no move or copy of content a library holds; no quarantine of a sensitive file and no removal
   of one unless a person set it; no two actions writing to one target, nothing existing there (only `stat`). `leave`
   has no problem. `discard` (Issue 105) has no target: only the rules of its source apply, a target it still carries
   is kept but not checked. A target in a managed area is no problem but marked (`into_managed_area`).
4. At creation an action with problems is stored as `leave` with the problems in its note, so a stored plan breaks no
   rule. `ChangeAsync` (`set`, `import`) applies all changes or none: the checks run over the plan as it would be, a
   refused change lists its problems, a changed action is `proposed` again. `DecideAsync` (`approve`, `reject`) re-runs
   the checks over the whole plan: `approve` confirms only actions without problems, a `single_decision` action only
   when named by id; verified, executed, failed and undone actions are not touched.

5. `AddAsync` (`sfo plan add`, https://github.com/crack666/smart_file_organizer/issues/136) adds files no accepted
   finding covers: what a library holds as `delete_source`, what is disposable as `discard`, always `proposed` and
   through the same checks. Left out are marked files, files an action covers, files or copies that are gone, and a
   folder judged one whole unless all of it goes (`PlanAddSkip`). It is the one way into a plan without a finding, and
   only on request: a first plan should show what is worth saving, not every copy.

A finding is the unit of a plan (`finding_key`, `unit` = its title): a bundle or the loose files of a folder, expanded
to folders and files by the actions. A plan stores its library jobs; a rescan sets the file and folder references of
its actions to null and keeps the paths.

## Plan execution

Issue: https://github.com/crack666/smart_file_organizer/issues/12 (with the deletion rule of its addendum of
12.11.2026). Commands: [cli.md, Executing a plan](cli.md#executing-a-plan); codes: [glossary.md, Plans](glossary.md#plans).
`PlanExecutor` (Application/Plans) is the only class that writes, moves or removes a file of a source or a library.

**What may be removed, and when.** An original leaves its place only when all of this holds, checked immediately before:
the action is confirmed; it is `verified` (step 1 done) and step 2 was asked for on its own (`--remove-sources`); the
checks of the plan pass again; the original has the size and modification time of the scan and the full checksum of
step 1; the file at the target is read whole again and has that checksum too (a stored checksum never counts, not even
`comparison_files.match_hash`, which only has to agree as well); `IFileSystemAccessor.SameFile` answers `different` for
the two paths (`same` and `unknown` both refuse: a link, a hard link or a volume reached twice). The original is then
renamed into the hold folder `<job root>/.sfo-hold/plan-<id>/action-<id>/<relative path>` on its own drive (a hold folder
on another drive is refused, `other_volume`). Only `sfo plan purge` removes a held original for good, and only while
the file at the target still has its checksum and is another file, so the last copy of anything is never removed.

**`discard`** (since 14.11.2026, https://github.com/crack666/smart_file_organizer/issues/105) is the one kind without a
copy: clutter the person wants gone. The same two confirmed steps apply, but there is no target to compare with. Step 1
checks the source against the scan and makes the action `verified` without writing anything; step 2 takes every file
the scan saw that is not held yet, refuses when the source holds a file the scan did not see or one changed, reads the
file whole for its checksum (size and modification time must not change meanwhile) and renames it into the hold folder
with a `hold` step whose `target_path` is null. `purge` removes such a held original without a copy check, since there
is none by intent; it is the only call that removes a discarded file for good, and it is never part of `apply`. The
hold folder lies on the drive of the source, so a discard frees no room until the purge; the run report (`held`) and
`sfo plan summary` (`hold`) say how much the purge would free.

**Roots.** `PlanExecutor.Roots.cs` (since 23.12.2026, https://github.com/crack666/smart_file_organizer/issues/148) reads
the root of the source and of every library the run touches (`ILibraryRootProbe`) before an open step is settled and
before the first action, and again wherever an action would be passed over or fail for the file system. A root that is
away throws `PlanFailure.RootUnreachable` (`root_unreachable`): no action is judged by files that are only out of reach,
a step begun stays `started` for the next run, and a stop in the middle carries the report of what was done.

**One run at a time, real places.** Since 31.12.2026 a run that executes holds `IPlanJournal.TryBeginRun` (a file beside
the database, opened exclusively); a second one gets `PlanFailure.RunActive`, because it would settle the open step of the
first as if that had been cut off. `RealPlace` follows the links on the way to a target, so `PlanChecks` refuses a target
that lies in the library by its name only. Junctions on a share are not followed: they name folders of the server.

**What the person saw.** The GUI passes the actions of its confirmation with kind and target (`PlanRunOptions.Shown`,
`PlanSelection.Shown`; before a purge also count and size of the held files), since 23.12.2026
(https://github.com/crack666/smart_file_organizer/issues/151). Only these run or are released, and one that is another by
now is skipped with `changed_since_shown`. `Shown` names no action one by one, so sensitive actions stay out. Until then
a run took whatever the plan held after the person had said yes, also when emptying the bin.

**Run, per action, in id order.** Every run loads the plan, the journal and the job's switch `keep_source`, and runs
`PlanChecks.CheckAll` again with existence at the target left out (what lies there is judged by content instead).

1. `ApplyAsync`, step 1, for `approved` actions only; a sensitive or `single_decision` action only when named by id.
   The source is listed without following a link (a link or junction in it, or on the way from the job root, is
   `source_has_link`), and must be the set of files of the scan with their sizes and modification times
   (`source_changed`, skipped). Before anything is written, whatever lies at a target must have the content of its
   original (`present`); else the action fails with `target_collision` and nothing is written. Each file is then copied
   to `<target>.sfo-partial` (`CreateNew`, write-through, modification time kept), read back whole, compared with the
   checksum of the original read just before, and only then named (`File.Move` without overwrite). A mismatch removes
   the partial copy and fails the action (`hash_mismatch`); copies of a failed action are taken back. `delete_source`
   writes nothing: it reads the library file and the original whole and compares. The action becomes `verified`; a
   `copy`, or any action of a job with `keep_source`, becomes `executed` and its original is never touched.
2. `RemoveSourcesAsync`, step 2, for `verified` actions, with the checks above; the action becomes `executed`. Source
   folders left empty stay where they are and are reported (`empty_folders`). At the end the move notice of every
   source folder of the plan is brought in line with the journal ([move-notice.md](move-notice.md)), unless
   `PlanRunOptions.Notices` is false; `UndoAsync` does the same for existing notices.
3. `UndoAsync`, newest action first: originals back from the hold folder (or, when purged, copied back from the checked
   file at the target, as for `delete_source` from the library), then copies this tool wrote removed once the original
   is back with its checksum and the copy is unchanged, then the target folders it created when empty, then the empty
   hold folders. Files it did not write (`present`, the library file of `delete_source`) are never removed. An action
   is `undone` when everything came back; else it keeps its state and the reasons (`target_changed`, `not_undoable`,
   `original_occupied`, `held_changed`). A purged `discard` cannot come back (`not_undoable`); a `discard` that is only
   `verified` becomes `undone` without a file being touched.
4. `PurgeAsync` removes held originals as above.

**Journal.** `IPlanJournal` (`PlanJournalRepository`, table `plan_steps`) writes every step as `started` before the file
system is touched and finishes it as `done` or `failed` afterwards. Finishing a `hold` step also writes the move
history (`moves`) in the same transaction; a finished `restore` or `purge` marks it. A run cut off (crash, Ctrl+C) leaves one step
`started`; the next run with `--execute` settles it first by what the file system shows: a partial copy is removed, a
copy carrying its name with the checksum of its original counts as done, an original found in the hold folder and not
in its place counts as held. Because an original is only ever renamed and a copy only named after its check, no state
in between loses a file. `PlanExecutionHooks` names the points between the steps where the tests cut a run off.

Not done here: renaming instead of copying on the same drive (step 1 always copies, so the original stays until its
own confirmation), the system recycle bin (the hold folder takes its place and is undoable on every system), reading
around the system cache on network drives (the target is read again through the normal file API).

## Memory: places, refresh, move history

Issue: https://github.com/crack666/smart_file_organizer/issues/86. Commands: `sfo scan --refresh`, `sfo places`,
`sfo where` ([cli.md](cli.md#memory)); codes: [glossary.md, Places](glossary.md#places).

- **Places.** `ScanJobService` records every completed scan at its place (`IPlaceRepository.RecordScanAsync`, table
  `places`, keyed by the full root path), with what `IVolumeProbe` (`VolumeProbe`, Infrastructure) learns about the
  drive. `PlaceService.ListAsync` adds whether the root is reachable now and the overview of the findings of the last
  job (`FindingService.ComputeAsync`, from stored data only).
- **Refresh.** `sfo scan <path> --refresh` creates and scans a new job, then `PlaceRepository.RefreshAsync` compares it
  with the previous completed job of the place in one transaction, by path, size and modification time: for unchanged
  files it copies `ai_results` (with the file status), `file_facts` and `user_overrides` to the new file rows (a
  reference to a folder of the old job is moved to the folder with the same path); checksums need no copy, since
  `content_fingerprints` is keyed by path and holds while size and time match. The rest goes to `scan_changes`
  (`new`, `changed`, `missing`, or `moved` when the move history says a plan took the file away). No file is read.
  Then the folders (`CarryFoldersAsync`): a folder of the new job whose path is in the old job, with the same scan
  status and no change at or below it, keeps the rows of `directory_verdicts`, `ai_directory_results` (pre-assessment
  and summary) and `directory_samples` of the old folder (folder references moved by path; the file ids in the members
  of a sample and in the outliers of a pre-assessment moved to the file of the same path), and its direct files keep
  their status (skipped under a whole, deferred to a sample). Phases 1 and 3 of `sfo analyze` find these folders done
  and ask nothing. Every other folder that was judged before, or is new, is reported as to be judged anew
  (`RefreshFolders.ToJudge`, not stored).
- **Move history.** `moves` holds every original that went into the hold folder (from the `hold` step), with source,
  target, checksum and time, and when it came back or was purged. It names no job and outlives jobs and plans.
- **Move notices.** `PlanExecutor` writes them (see Plan execution); `ScanEngine` leaves a notice and the hold folder
  out of the scan and stores the entries of a notice in `notice_entries`.
- **Where.** `PlaceService.WhereAsync` answers from `moves`, `notice_entries`, `file_nodes` of all jobs and
  `content_fingerprints`; for a checksum from `moves` and `content_fingerprints`.

- **Library holding written forward.** Finishing a `copy` or `present` step also runs `LibraryLedger.RecordAsync`
  (Infrastructure) in the same transaction: the file at the target becomes a row of the plan's library job whose root
  holds it (`file_nodes`, as a scan would list it, kind and markers from the source file; a row the scan had is used as
  it is), its checksum goes to `content_fingerprints`, and the source file becomes `backed_up` in the newest comparison
  of the source against that library, matched to that row. `library_entries` keeps what changed and what the comparison
  said before. A finished `uncopy` (undo, or a failed action taking its copies back) runs `RevertAsync`: the comparison
  row is put back, an added library row and the fingerprint go. `PlanService` leaves the sources the plan wrote forward
  itself out of `already_in_library`, so step 2 still runs. A later scan of the library is a new job and lists each
  copy once; a refresh pairs it with the written-forward row (same path, size and time) and reports nothing new. Not
  written forward: the folder rows and counts of the library job (`directory_nodes`, `scan_jobs.total_files`,
  `places.files`), which a new scan brings up to date; until then the copy is a file of the job without a folder row.
  (Until this was built, the copy counted as backed up only after the library was scanned or refreshed again.)

## AI flow (current architecture)

The post-scan AI pipeline runs as three sequential phases coordinated by `AiClassificationCoordinator`:

### Phase 1 — Directory verdict and pre-assessment (`DirectoryPreAssessmentService`)

Every directory of the job gets a verdict: what lies here, and can it be handled as a whole
([#7](https://github.com/crack666/smart_file_organizer/issues/7)). Values are fixed English codes,
defined once on the Domain enums and shared by database, JSON and prompts (`VerdictCodes`; all codes in
[glossary.md](glossary.md)). Until schema step 13 (12.11.2026) they were German (`einheit`, `gemischt`, ...);
the parser still reads those words in a model answer and stores the code. People see words from
`CodeLabels` (English or German, by the summary language), never the code itself:

| Verdict | Meaning |
|---|---|
| `unit` | project, program, game or backup that only makes sense as a whole; never split up |
| `uniform` | collection of similar content (photos of one trip, invoices of one year) |
| `mixed` | storage without a common purpose (desktop, downloads); handled file by file |
| `empty` | no files, neither directly nor below |
| `system` | operating system, tool or cache data, or excluded by the scan |
| `dump` | copy of a phone, computer, user profile or removable drive; only a rule gives it, never the model |

Retention is `keep`, `review` or `disposable`; the source is `rule` (a rule decided, no model
call) or `model`.

1. All `directory_nodes` of the job are loaded, including directories the scan skipped. Directories with
   a verdict in `directory_verdicts` are done (resume); rows with an error are retried.
2. For each pending directory `DirectoryProfileBuilder` computes a profile from scan data only:
   distribution by extension and file type (count and bytes), oldest and newest modification and the
   span in days, naming patterns (`camera`, `date-prefix`, `screenshot`, `copy-suffix`), unit markers
   (`dir:.git`, `dir:node_modules`, `file:package.json`, `ext:.sln`, `program:exe+dll`,
   `game:exe+_Data`, backup images, …) and a hint (`uniform` from 80 % of one file type or naming
   series, `mixed` from three or more types with none above 50 %).
3. `DirectoryVerdictRules` decide the clear cases without the model, in this order: below a directory
   judged `unit` (`inside-unit`), skipped by the scan (`scan-skip`), a link the scan did not enter
   (`link`, `system`), a folder the scan could not read (`scan-error`: no verdict, the error names the cause, and a
   parent judged from its subdirectories leaves it out, but is `scan-error` itself instead of `empty` when the others
   are empty, since 23.12.2026), name starting with a dot
   (`hidden`), inside a dump at or below one of its noise paths (`dump-noise`), at or below a `system_places` path of
   the patterns (`system-place`, `system`; [bundles.md](bundles.md#pattern-file)), unit markers
   (`marker`), a dump (`dump`), no files and no subdirectories (`empty`), exactly one file and no subdirectory
   (`single-file`: `uniform` without retention, the file is judged and the folder follows it). The rules `link`, `scan-error`,
   `system-place` and `single-file` were added on 13.11.2026 (https://github.com/crack666/smart_file_organizer/issues/67).
   `dump` uses the one recognition the bundles and the library review use (`BundlePatterns.Recognise`,
   `bundle-patterns.json`, or `Bundles:PatternsFile` when set). Unpacked software is a `unit`, so
   everything inside it is `inside-unit` and none of its files is judged one by one. A copy of a phone,
   a user profile, a system drive or a USB stick gets the verdict `dump` (retention `review`) and is no
   unit ([#59](https://github.com/crack666/smart_file_organizer/issues/59)): below it, a directory at or
   below a `noise_paths` entry of the patterns (`AppData`, `Android/data`, `Lokale Einstellungen`; `Cookies` is not one)
   is `system` by `dump-noise` with retention `review`, and its files are skipped; every other part,
   the worth-keeping ones (`Documents`, `DCIM`) and folders no pattern names, goes on through the rules
   and the model like any directory. Files directly in the dump root (`NTUSER.DAT`) are analysed with
   `analyze_all`. The scan root is recognised as well (only signatures with `at_root`), so a profile
   gets the same verdicts whether it is the scan root or lies below it; a dump inside a dump (a phone
   backup in the documents of a profile) is a dump of its own, and its own noise paths count from it.
   Until Issue 59 (13.11.2026) every dump was a unit and the scan root was never one
   ([#50](https://github.com/crack666/smart_file_organizer/issues/50), measured on the corpus of
   [evaluation.md](evaluation.md)). Verdicts stored before schema step 16 stay as they were; a job
   needs a new scan (or a new job) to get `dump` verdicts. The bundles split a dump the same way, but
   count a folder no pattern names as noise ([bundles.md](bundles.md#worth-keeping-and-noise)); the
   verdict judges it, because a folder of its own name may hold anything.
4. Directories are processed level by level from the root. What no rule decides goes to the model in
   parallel (`PreAssessDirectoryAsync`): file list, subdirectory names and the profile. The model returns
   verdict, purpose, retention and reason, together with `homogeneity`, `dominant_type`, `theme` and
   `anomalous_files`. Until 18.11.2026 prompt and schema also asked for `sampling_strategy` and
   `suggested_sample_size`, which nothing had followed since Issue 8; they are gone, and an older stored
   answer that carries them is read without them
   ([#111](https://github.com/crack666/smart_file_organizer/issues/111)).
   `PreAssessmentResponseParser` reads the answer; a missing or unknown verdict is stored as an error.
   A directory the model judges `unit` spares all calls below it.
   A folder the scan recorded `shallow` (a program folder it did not enter) has rows for its files but
   not for its subfolders, only their count. Profile and prompt carry that count with the note that the
   subfolders are not listed (`DirectoryProfile.SubdirectoriesNotListed`), and the rules `empty` and
   `single-file` apply to fully scanned folders only, so a shallow folder is never taken for a leaf.
5. Directories without direct files but with subdirectories are decided last, bottom-up, from their
   subdirectories (`container`): all empty → `empty`; only system → `system`; all units, all dumps
   (a `Users` folder with several profiles), or all `uniform` with the same dominant file type →
   `uniform`; otherwise `mixed`.
6. The verdict is stored in `directory_verdicts`; the pre-assessment in `ai_directory_results`
   (phase=`pre_assessment`) for directories Phase 2 and 3 work on. Directories inside a unit get no
   pre-assessment row and no summary of their own.
7. The verdict, not the model's sampling fields, decides what happens to the files
   ([#8](https://github.com/crack666/smart_file_organizer/issues/8)): units and system directories
   (by rule or by the model) get `sampling_strategy = skip` and their files are marked `Skipped`;
   uniform directories with more eligible files than the sample size get `stratified_sample`;
   everything else, including a model verdict "empty" for a directory that has files, `analyze_all`.
   Anomalous file names from the model are resolved to ids and later drawn as outliers.
   Before Phase 2 counts its files, `IFileRepository.ReleaseStaleSkippedAsync` sets back to
   `Discovered` every file that is `Skipped` without a reason that still holds: no result, no
   `analysis_skip`, and its directory judged neither `unit` nor `system`. Such rows come from databases
   written while the model chose a random sample, and from a directory judged again with another
   verdict ([#111](https://github.com/crack666/smart_file_organizer/issues/111)).

`DirectoryQueryService.GetVerdictAsync` and `GetVerdictsAsync` read verdicts with their profile.
The CLI read commands use `JobReadService` (see [Read side](#read-side-for-the-cli)).

### Phase 2 — Per-File Classification, in stages (`ClassificationService`, `DirectorySamplingService`)

Staged since [#8](https://github.com/crack666/smart_file_organizer/issues/8): sample first, single
judgement only where the sample disagrees or the directory is mixed. Quality comes before throughput:
whenever something is unclear the directory is raised to mixed and every file is judged.

**Plan.** For every directory judged `uniform` without a sample, `DirectorySampler.Draw` picks the
members from its eligible files (image, video, document):

- sensitive files (rule markers, `SensitiveOutputGuard.IsSensitive`): always, on top of the sample size;
  they never inherit;
- outliers, at most a third of the sample: files the pre-assessment named anomalous, smallest and
  largest, oldest and newest, sizes ten times off the median;
- strata: every extension group (`.jpeg` counts as `.jpg`, and so on) at least once, the remaining slots
  by largest deficit against its proportional share.

Within a group the order is FNV-1a of seed and file name; the seed is FNV-1a of job id and relative
directory path. The same directory in the same job therefore always draws the same files, whatever the
listing order. A directory with no more files than the sample size is drawn completely (nothing
inherits, but the sample still checks the verdict). More extension groups than the sample size raise the
directory to mixed at once. `IDirectorySampleRepository.CreateAsync` stores the sample (state `open`)
and sets the other eligible files from `Discovered` to `Deferred` in one transaction.

**Judge.** One producer-consumer pass over `Discovered` files, as before:

1. `GetPendingAiAnalysisAsync` selects all `Discovered` files of the job (until 12.11.2026: only Image, Video,
   Document; since then every type, [#22](https://github.com/crack666/smart_file_organizer/issues/22)); `Deferred` files
   are not selected. The sample still draws only images, videos and documents, so the other files of a uniform
   directory are judged one by one (by rule or by the model)
2. `IClassificationInputPreparer` (implemented by `AiClassificationInputPreparer` in `Infrastructure/Content`) builds the
   evidence (`OllamaClassificationInput`): content for the model, **facts** read without the model, and two lists,
   `Contains` and `Missing`, that tell the model what the evidence holds and what it lacks, so it does not guess.
   The first 4 KB decide the format (`FileSignature`, fact `detected_format`); for `Other`/`Unknown` files the format
   routes the file (a `.dat` that is a JPEG is read as an image).

   | Kind | Facts (source `metadata` unless noted) | Content for the model | Typical "missing" notes |
   |---|---|---|---|
   | Image | `width`, `height`, `taken_at`, `device`, `has_location` (true only; coordinates are never read out), `image_origin` (`rule` with a certainty: `camera`, `screenshot`, `scan`, since 23.11.2026 also `download` and `received`) | the image (JPEG, PNG, GIF, WebP up to `MaxImageUploadBytes`); SVG as source text | capture date, device, origin, pixels of HEIC/TIFF/RAW or oversized files |
   | Video | `duration_seconds`, `width`, `height`, `taken_at`, `device`, `has_location` | two still frames (10 % and 50 %) if `ffmpeg` is on the PATH; the video itself never | frames without the tool, sound and picture content |
   | Audio | `title`, `artist`, `album`, `duration_seconds`, `audio_kind` (`rule` with a certainty: `speech`, `music`, since 23.11.2026 also `audiobook`, `podcast`, `sound_effect`) | genre, year, format, channels, bitrate as text | sound content (no transcription), tags |
   | Archive (ZIP, RAR, 7z, TAR) | `entry_count`, `unpacked_bytes`, `encrypted`, `archive_content` (`rule`: `photos`, `documents`, `media`, `software`, `code`, `mixed`) | listing of the first 60 entries (name, uncompressed size); at most 10,000 entries are read; nothing is unpacked | contents; `.gz`, `.bz2`, `.xz`, `.iso` are not listed |
   | PDF | `page_count`, `has_text` | embedded text of the first pages up to 6,000 characters; page 1 rendered; for a PDF without text (scan) also the middle page (up to `MaxDocumentUploadBytes`) | text of later pages, document properties |
   | Office (OOXML, ODF) | `title`, `author`, `created_at`, `page_count` | document text (12,000 characters); a package with more than 10,000 entries, a part unpacking to more than 16 MiB or all parts read together to more than 32 MiB is not read (`OfficePackage`) | legacy `.doc`/`.xls`/`.ppt` text; `document text: not read, <limit and part>` for a file over a limit |
   | Code, text, text-like `Other` | — | text excerpt | — |
   | Program, library, font, database, unknown binary | `detected_format` | none: a **rule result** (`RuleResult`), no model call | file content |

   Archive entries: their names run through the name rules for sensitive files (`SensitiveFileRules.MatchArchiveEntries`);
   a hit marks the archive itself with origin rule and rule ids `entry:<rule>` before the model sees it, so a zip with a
   number for a name that holds bank statements is `finance`. An archive whose `archive_content` is `documents` or `photos`
   is stored as worth keeping and never as a trash candidate (`ApplyArchiveContentRule`).

   Rule results: installers and programs → `SoftwareInstaller`, libraries and fonts → `SystemFile`, `Thumbs.db` →
   `TrashCandidate`, other databases → `ReviewNeeded`, unknown binaries → `Unknown`. They are stored with
   `is_ai_result = 0` and `model_used = rule:<id>` (`rule:program`, `rule:unknown-binary`, ...).
   Before any file is read, the name decides system files of a profile (since 13.11.2026, Issue 67): registry hives
   and their logs (`NTUSER.DAT`, `ntuser.dat.LOG1`, `UsrClass.dat`), `ntuser.ini`, `desktop.ini`, `.DS_Store` and
   `IconCache.db` → `SystemFile` by `rule:system-file`; the lock files of Office (`~$Brief.docx`) and LibreOffice
   (`.~lock.Brief.odt#`) → `SystemFile` by `rule:office-lock`.
3. Otherwise `ClassifyAsync` sends a structured `/api/chat` request with `think: false`. Every phase (pre-assessment,
   classification, second check, summary) sends its fixed task as the system message, character for character the same
   for all calls of the phase (classification: system prompt, guidance, markers, language, then the keep hint block when
   asked), and only the file or directory as the user message, so the server can take the fixed part from its prompt
   cache (since 13.11.2026; before, the guidance followed the file details). The user message lists the facts as
   reliable (`taken_at: 2019-07-14T10:22:33 (metadata)`), then "The evidence contains" and "Not available (do not guess these)"
4. `ParseResponse` handles gemma4's field aliasing (`classification` → `category`). A missing `confidence` is not
   assumed (until 12.11.2026 it became 0.85): it stays 0, `ConfidenceMissing` is set and the answer gets a second check
5. The schema also asks for `sensitive` (array of marker tokens); parsed into `FileClassification.SensitiveMarkers`
6. For files of mixed and uniform directories the schema also asks for `keep_hint` (`temporary` or
   `worth_keeping`), with `keep_reason` only for `temporary` (optional in the schema); uniform ones too, so that the hint
   is there if the sample escalates. Since 13.11.2026 the answer has no `suggested_target` (targets come from the
   library match) and `summary` is one short sentence of at most 200 characters; older stored answers are still read
   **Description (stage 1 of https://github.com/crack666/smart_file_organizer/issues/37, since 13.11.2026).** The same
   call describes what is to be seen, as facts with source `model` (`OllamaService.DescriptionOf`,
   `ParseDescription`): for a picture the model sees (an image or video frames are attached) `scene`, `activity`,
   `setting`, `season`, `occasion`, `people`; for a document `document_kind`, `issuer`, `year`. The fields are asked
   through the answer schema only, all required for their kind, so the system message stays one text for every
   file and only pictures and documents get the few extra codes and words in their answer; a file the rules marked
   is not described. `unknown`, empty texts and a year 0 are not stored. Codes: [glossary.md](glossary.md#fact-key-filefactkey)
7. A marked file (rule or model) proposed as `TrashCandidate` is stored as `ReviewNeeded`, one proposed as
   `temporary` as `worth_keeping` (the model's reason is replaced by a neutral one)
8. Second check (see below): an unsure or contradicted answer is asked again before anything is stored
9. Result stored in `ai_results` with `origin = model` (`rule` for a rule result), `certainty` and `evidence`
   (`{"contains":[...],"missing":[...]}`), even when the run is being stopped; facts and the description of the
   stored answer (`FileClassification.DescribedFacts`; none after a disagreement or a failed call) replace the file's
   rows in `file_facts`. For a file marked sensitive (rule or model), free-text facts (`title`, `author`, `artist`,
   `album`) and every description are not stored. File status becomes `AiAnalyzed` (rule or model result) or `Error`

**Second check** ([#23](https://github.com/crack666/smart_file_organizer/issues/23); `ResultCheckRules`,
`SecondCheckOptions`). What the tool calls sure has to be right, and what is unsure has to show as unsure. The
confidence a model states about itself is weakly calibrated, so certainty rests on agreement between independent
signals. `ResultCheckRules.Find` lists what speaks against a first answer (codes in `CheckReason`):

| Reason | When |
|---|---|
| `missing_confidence` | the model gave no confidence |
| `low_confidence` | confidence below `BelowConfidence` (0.7) |
| `unclear_category` | `ReviewNeeded` or `Unknown` |
| `kind_mismatch` | `Photo`/`Screenshot` for a file that is no image, `Video` for no video, `Audio` for no audio; header bytes (`detected_format`) decide, the extension where the header is ambiguous (`mp4`, `mp3` a weak test). An ISO media file is told apart by the brands of its `ftyp` box since 18.11.2026: `heif` and `avif` are images, `quicktime` a video, `m4a` audio, anything else `mp4`; facts stored before still say `mp4` for a HEIC or MOV, which is why `mp4` alone decides nothing |
| `rule_disagrees` | an unambiguous metadata rule: `image_origin = screenshot` against `Photo`, `image_origin = camera` with a device against `Screenshot`. The rule sets the category, no second call. A scan is not forced: a scanned print may be a photo. Also the type limit (rule note `type_limit`, since 13.11.2026, https://github.com/crack666/smart_file_organizer/issues/67): a video stays `Video`, audio `Audio`, a code file `Code`; besides its kind the model may only choose `TrashCandidate` or `ReviewNeeded` (code also `SystemFile`). Any other answer is set to the kind and no second call is made, even when other reasons are present; the type limit is checked before `kind_mismatch` and also after a second call |
| `verdict_disagrees` | retention of the directory verdict `disposable` and importance High or Critical, or `keep` and `TrashCandidate` or keep hint `temporary` |

Any reason except `rule_disagrees` leads to a second call, made right after the first in the same worker: the
preparer runs again with `EvidenceDepth.Extended` (PDF text up to 24,000 characters plus the middle and last page
rendered, 300 archive names, four video frames, 24,000 characters of text in the prompt), and the prompt gets a
context section with verdict, purpose and retention of the directory and up to `MaxNeighbours` (20) other files
with their category so far. It never sees the first answer. `ResultCheckRules.Combine`:

- same category, same keep hint (when both have one), and the second fits the kind rule: `agreed`, the second
  answer is stored, confidence `1 - (1 - c1)(1 - c2)` (a missing one counts as 0.5), certainty `certain`
  (`review` if the agreed category is `ReviewNeeded`/`Unknown`);
- the first broke the kind rule and the second fits it: `corrected`, the second stands, `likely`;
- otherwise `disagreed`: category `ReviewNeeded`, the higher importance, the lower confidence, no target, keep
  hint `worth_keeping` if either says so, all markers, a summary naming both categories only (no model text);
  certainty `review`;
- second call failed: `failed`, the first answer stays as `uncertain`.

Second check off (`Enabled = false`) or a file a person corrected (`user_overrides`): no call, outcome
`skipped`, `uncertain`. Every check is a row in `result_checks` with reasons, outcome, rule note and both answers
as JSON, written in one transaction with the result (`IClassificationRepository.SaveAsync`); rows are only
added. The sensitive review rule runs on both answers and on the stored result, so a marked file never becomes
`TrashCandidate` or `temporary` after a check either. A stop during either call stores nothing for the file: it
stays `Processing` and is judged anew on resume (also a first call that failed only because the run stopped; until
12.11.2026 that was stored as an error).

Certainty (`ai_results.certainty`, `ResultCertainty`) without a check: `certain` when a rule fact says the same as
the model (`image_origin` camera/screenshot/scan with Photo/Screenshot/DocumentScan, `audio_kind` with Audio),
otherwise `likely`. Rule results: `certain` at rule confidence 0.9 or more, else `uncertain`. Inherited results:
`likely`. When a sample confirms, its agreeing members go from `likely` to `certain` (the file fits the confirmed
sample of its directory). A member left in `review` is `ReviewNeeded` and therefore deviates, so a sample whose
members contradict their verdict escalates instead of passing the contradiction on to inherited files; inherited
results themselves are not checked one by one (they carry the sample's result and were never looked at).

Settings (`SecondCheckOptions`, configuration section `SecondCheck`): `Enabled` true, `BelowConfidence` 0.7,
`CheckUnclearCategory` true, `CheckVerdictContradictions` true, `MaxNeighbours` 20. Starting values; the
measurement of [#10](https://github.com/crack666/smart_file_organizer/issues/10) should set them.

Rule results (`origin = rule`) stay out of samples: they cost no call and would mix other kinds of files into the
majority vote.

**Retry.** `sfo analyze --retry-errors` calls `IFileRepository.ReleaseFailedAsync` before the pass: files with
status `Error` (not those a person corrected) go back to `Discovered`. Every write of a result counts
`ai_results.attempts` up and keeps the error it replaces in `previous_error`; a second call of a check is not an
attempt.

**Resolve.** `DirectorySamplingService.ResolveAsync` evaluates every `open` sample whose members are all
done (`DirectorySampler.Evaluate`). Members are counted by purpose (`DirectorySampler.PurposeOf`): `Photo`
and `Video` are one purpose (the photos and the phone clip of one occasion), and `Document`, `Invoice`,
`Letter`, `PersonalDocument` and `DocumentScan` are one purpose (kinds of documents); every other category
is a purpose of its own. Failed members count as deviating. The sample confirms only if

- one purpose is the clear majority and its most frequent category is a real one (not `Unknown` or
  `ReviewNeeded`), and
- the deviating and failed members are at most `MaxDeviationShare` of the sample, rounded down, but at
  least one (`ToleratedDeviations`): a single outlier never tips a small sample.

Otherwise the directory is raised to mixed, with two exceptions
([#50](https://github.com/crack666/smart_file_organizer/issues/50), from the first measurement with real
models):

- A directory with at most `SmallDirectoryMaxFiles` eligible files keeps the verdict of its
  pre-assessment whatever its sample says (state `confirmed`, reason "Kept: …"). All its files are members
  and judged on their own, nothing inherits, and two or three files make no majority worth the name; the
  pre-assessment saw the whole file list.
- A member the model marks sensitive although the rules had not does not raise the directory: the file
  carries its marker and the verdict stands. Other files may hold more of the same, so none of them
  inherits: `ConfirmAsync` gets no inherited results and returns the `Deferred` files to `Discovered`, and
  another pass judges them one by one. (Until 12.11.2026 such a sample raised the directory to mixed, so a
  folder of letters with one private letter was never uniform.)

Confirmed (`ConfirmAsync`, one transaction): every file still `Deferred` gets an `ai_results` row with
`origin = inherited`, `is_ai_result = 0`, `inherited_from_directory_node_id`, the most frequent category of
the majority purpose (on a tie the general one, `Photo` or `Document`), the most frequent importance and
target of the members in that category, `model_used` empty, and the lowest confidence of those members
capped at `InheritedConfidenceCap`; status `Inherited`. A `Deferred` file that gets no inherited result
returns to `Discovered`.
Contradicted (`EscalateAsync`, one transaction): the verdict becomes `mixed` with the old one in
`escalated_from` and the reason in `escalation_reason`, the `Deferred` files return to `Discovered`, a
summary written while it was uniform is dropped. Another pass then judges them; the loop ends when a
resolve escalates and releases nothing.

A stopped run leaves samples `open` and their files `Deferred`; the next run skips planning for them,
judges the remaining members and resolves. No directory is ever half inherited.

Thresholds (`DirectoryAnalysisOptions`, configuration section `Sampling`; the sample size falls back to
`Ollama:MaxSamplesPerDirectory`): `MaxSamplesPerDirectory` 15, `MaxDeviationShare` 0.1 (one outlier in
15 is tolerated, two escalate; one outlier in a sample of six is tolerated too), `SmallDirectoryMaxFiles` 3,
`InheritedConfidenceCap` 0.6. These are starting values; the measurement
of [#10](https://github.com/crack666/smart_file_organizer/issues/10) should set them.

A focused rescan of a directory forgets its sample, judges it again, draws a new sample if it is uniform,
judges the members and resolves, so it spends the same calls as a run. It reads the direct files only: subdirectories of
a folder the scan could not read are stored as errors (`not read yet`), to be rescanned in turn (since 23.12.2026).

### Phase 3 — Directory Summaries (`DirectorySummaryService`)

1. All directories ordered deepest-first (bottom-up synthesis)
2. Directories already in `ai_directory_results` (phase=`summary`) are skipped
3. Directories without a pre-assessment are skipped
4. Mixed directories (also raised ones) and directories without a valid verdict go to the model. For all
   others the verdict already carries purpose and reason, and their files were either not analysed or
   inherited one result: `BuildVerdictSummary` writes the summary from the verdict (plus the outcome of a
   confirmed sample) without a model call, `model_used` empty, `theme` the verdict code
5. For the model: fetch all file nodes via `GetByDirectoryAsync` and build `summaryLines` (per file
   `Classification.Summary` if available, else `name — FileType`)
6. If `summaryLines` or `anomalyDescriptions` non-empty → call `SummarizeDirectoryAsync`
7. Result stored in `ai_directory_results` (phase=`summary`)
8. Displayed as a banner in the UI via `MainViewModel.SelectedDirSummary`

### Pipeline coordination

- Single `IsAvailableAsync` check at start of `AiClassificationCoordinator.StartOrResumeAsync`
- `think: false` in all three phase request bodies
- Full prompt + truncated response logged at `Information` level per Ollama call; the second call of a check
  (more content, names of neighbouring files) at `Debug` only
- Pause/resume/cancel supported at any phase boundary via `WaitIfPausedAsync`

### When the model server goes away

https://github.com/crack666/smart_file_organizer/issues/63. A model server that restarts, is
updated or runs out of memory must not leave a run with hundreds of stored errors. Two layers keep
"the server is gone" apart from "this item fails"; neither knows Ollama, so a second provider
(https://github.com/crack666/smart_file_organizer/issues/53) uses them unchanged.

The provider is selected with `Model.Provider` or `--provider`: `openai_compatible` (`/v1/chat/completions` and
`/v1/models`; the default since 23.12.2026, https://github.com/crack666/smart_file_organizer/issues/145) or `ollama`
(`/api/chat` and `/api/tags`; the default until then). The shipped `appsettings.json` names neither provider nor
address nor model, so `ModelProviders.FromSettings` can tell older user settings, which hold an address or model under
`Ollama` and no provider, from a fresh setup, and keeps them on Ollama. `OllamaOptions.BaseUrl` follows the provider
until an address is named.
Images go out as data URLs on the OpenAI path and as base64 on the Ollama path. A key comes from
`Model.ApiKey` or the environment variable named by `Model.ApiKeyEnv` and is never written to a
command's output. `Model.ExtraBody` and `Model.Metadata` are merged into each request.
`Model.Profiles` plus `--profile` sets provider, model, `num_ctx`, temperature and parallelism for
one run. `sfo doctor` reports the provider, whether the server is refusing (429/503), and how many
short calls it actually answered at once; a higher `--parallel` only queues inside Ollama when
`OLLAMA_NUM_PARALLEL` is lower. `sfo eval` stores the provider and the address without a key.

**One call: `ModelHttpSender` (Infrastructure/ModelServer).** Retries a request on connection errors,
timeouts, 429, 502, 503 and 504, up to `Ollama.MaxRetries` further attempts, with pauses of
`RetryDelaySeconds`, doubled each time, or the server's `Retry-After` up to `MaxRetryAfterSeconds`.
After a timeout it probes `/api/tags`: no answer means the server is gone; an answer means this request
is slow, and when every attempt timed out that is an error of the item. Every other status (400, 404,
500) goes back to the caller and becomes an error of the item at once. A call that never reached the
server throws `ModelServerUnavailableException` with a `ModelServerFailure` code
([glossary](glossary.md#model-server)); `IOllamaService` returns errors only for answers it got.

**One run: `ModelServerGate` (Application).** Every model call of the three phases and of the second
check goes through `CallAsync`. It counts `ModelServerUnavailableException`s in a row; the first answer
resets the count.

1. At `OutageAfterFailures` failures in a row the server counts as down. The gate cancels the calls still
   in flight (with `MaxParallelRequests` above 1 several run at once); their items stay open and the
   failure does not count against them. New calls wait at the gate.
2. One waiter stores the wait in `model_server_waits` (shown by `sfo status`), reports `waiting`, and
   probes every `ProbeIntervalSeconds` (longer when a busy server asks for it with `Retry-After`) until the server answers
   and lists the model (`IsReadyAsync`), touching `checked_at` each time.
3. Back: the model is loaded first with an empty chat request, allowed `WarmupTimeoutSeconds`, so the
   first held calls do not time out on a cold load. Then `resumed`, the row is removed, held calls go on.
   The outage is over at that point, not only once a held call succeeds: a new one needs
   `OutageAfterFailures` failures in a row again, and failures count against their items again.
4. Longer than `MaxWaitMinutes` since the server counted as down: `given_up`, `ModelServerLostException`, the
   run ends with exit code 4 (CLI) or `Unavailable` (GUI). Nothing open is stored as an error.

What happens to the items left open: phase 2 puts the file back to `discovered` and repeats the pass;
phases 1 and 3 ask the open folders of a level or batch again; an outage during the second check drops
the first answer too and the file is judged anew, so a result never rests on half a check. A file
whose own call brings the server down every time would hold the run forever, so after
`MaxOutagesPerItem` failures that happened while the server counted as up, it is stored as an error.
A busy server (429, 503) never counts against an item.

| Setting (`ModelServer`) | Default | Why |
|---|---|---|
| `RetryDelaySeconds` | 2 | A hiccup or a proxy restart is over within seconds; doubling reaches 4 s and 8 s before the run decides the server is gone. |
| `MaxRetryAfterSeconds` | 60 | Honour the server, but not an hour: after that the probe interval takes over. |
| `OutageAfterFailures` | 3 | One failure can be a broken connection; three in a row, each after its retries, is an outage, and a single bad file never reaches it. |
| `ProbeIntervalSeconds` | 10 | A restart takes 10 to 60 s; probing more often only loads the log. |
| `ProbeTimeoutSeconds` | 5 | `/api/tags` answers in milliseconds on a live server. |
| `MaxWaitMinutes` | 30 | Covers a restart, an update and pulling a model again; a server away longer needs a person, and the job stays resumable. |
| `WarmupTimeoutSeconds` | 600 | Loading a large model from disk after a restart can take minutes. |
| `MaxOutagesPerItem` | 3 | A file that crashes the server three times is an error of that file, not an outage. |

`Ollama.MaxRetries` (default 2) bounds the attempts of one call; until this change it was in the
settings but not read. `Ollama.TimeoutSeconds` (180) is the limit per attempt; until this change the
`HttpClient` of the model service kept its own default of 100 s, which cut every longer call short while
the message said 180 s.

Every call also caps its answer (`num_predict`, since 13.11.2026), well above what a sound answer needs,
so a derailed answer stops early instead of running into `TimeoutSeconds`: `Ollama.ClassificationMaxAnswerTokens`
(512, also the second check; a classification answer averaged 108 tokens, measured 13.11.2026 before it was
shortened), `Ollama.PreAssessmentMaxAnswerTokens` (2048, it lists anomalous files) and
`Ollama.SummaryMaxAnswerTokens` (1024). An answer that stops at the cap (`done_reason` `length`) is a passing
error: it is asked once more, and a second cut-off is stored as the error of the file or directory, never parsed
as a partial result.

## Sensitive files

Spec: [#9](https://github.com/crack666/smart_file_organizer/issues/9); the decision and its limits are in [engineering-decisions.md](engineering-decisions.md#8-sensitive-files-local-and-external-readers).

- `SensitiveMarker` (Domain, flags) with fixed tokens in `SensitiveMarkerNames`: `credentials`, `keys`, `private_message`, `identity`, `finance`, `health`. Database and JSON use the tokens, comma-separated, `NULL` for none. Dapper cannot read an enum through a type handler (it calls `Enum.Parse`), so `SensitiveMarkerColumnMap` maps the column `sensitive_markers` of `file_nodes` to a private string property that parses the tokens, and `ClassificationRepository` reads it from `ai_results` under another name and parses it in `Row.Finish`; until 12.11.2026 every read of a folder with a private-message marker failed (then stored as `private_nachricht`). Until step 13 (12.11.2026) the codes were German (`zugangsdaten`, ...); see [glossary.md](glossary.md).
- `SensitiveFileRules` (Application/Sensitivity) runs in `ScanEngine` and `ScopedRefreshService` for every file: exact names, extensions, folders, keywords, and for files up to 256 KB that are not image, video, audio, archive, executable, font or database a header probe of the first 8 KB through `IFileSystemAccessor.ReadPrefix`. Result: `FileNode.SensitiveMarkers` and `SensitiveRule` (rule ids such as `name:id_rsa`, `header:private-key`).
- The local model reports markers in the Phase 2 call (`FileClassification.SensitiveMarkers`).
- `SensitiveOutputGuard` (Application/Sensitivity) is the single exit for file data:

```csharp
// the configured disclosure (Sensitive:Disclosure, a DI singleton), plus the flag
var options = configured with { IncludeSensitive = includeSensitiveFlag };
FileOutputRecord record = SensitiveOutputGuard.Project(fileNode, options, textExcerpt);
string json = SensitiveOutputGuard.ToJson(record);   // or ToJson(records) for an array
```

`fileNode` needs `Classification` and `Override` loaded (as `IFileRepository.GetByIdAsync` and `GetByDirectoryAsync` return them). `SensitiveOutputOptions` is the one place that decides what a marked file shows (since 14.11.2026, https://github.com/crack666/smart_file_organizer/issues/99): `ShowsStructure` (names, subfolders, descriptions of folders), `ShowsClassification` (category, importance, confidence, short facts), `ShowsContent` (summary, excerpt, raw response, errors, free-text facts, full checksum) and `ShownFacts`. With `Disclosure` `Open` (default) a marked file shows everything except, for access data (`AccessDataMarkers`: credentials, keys), its content; with `Restricted`, the behaviour before that date, a protected record has `protected: true`, the marker tokens in `sensitive`, a neutral `summary`, and `null` for excerpt, raw response, model summary, target, importance, confidence, model and error. An access-data record (any setting, also with `IncludeSensitive`) keeps category, importance, confidence and model, with a neutral `summary` and `null` for excerpt, raw response and errors. `ScanExportService` formats the same record as CSV (columns `sensitive` and `sensitive_rule` appended at the end). `JobReadService`, `LibraryTargetService`, `FindingCandidateService`, `duplicates` and `compare` ask the same options.
- `DirectoryTextGuard` (Application/Sensitivity) withholds model texts about a directory that name a marked file of its subtree whose structure the disclosure withholds (name check, a second net; with `Open` nothing is withheld for names).
- `DirectorySummaryGuard` (Application/Sensitivity) decides whether a Phase 3 summary may be shown: `ai_directory_results.marked_inputs` lists the marked files that entered it as their neutral line; a summary that misses a file marked since then, and whose content the disclosure withholds, is withheld and rewritten by the next analysis.
- `SensitiveRulesBackfill` (Application/Sensitivity) runs the header rules again, before Phase 1, for files whose `file_nodes.sensitive_rules_version` is missing or lower than `SensitiveFileRules.Version`.
- Prompts and model answers are logged under the category `ModelTraffic` (Debug). The CLI drops that category on stderr and writes it, with `--verbose`, to `sfo-debug.log` next to the database (`DebugFileLoggerProvider`); for a marked file the prompt and answer are replaced by a placeholder. https://github.com/crack666/smart_file_organizer/issues/33

## Read side for the CLI

`JobReadService` (Application) answers `sfo summary`, `dirs`, `files` and `show`
([cli.md](cli.md#reading-results)); `IJobReadRepository` / `JobReadRepository` hold its SQL.

- Read-only: the job is read through `IScanJobRepository`, not `ScanJobService.GetJobAsync`, which may store a normalised status.
- Files are streamed (`StreamFilesAsync`, Dapper unbuffered), so a listing holds one page in memory. The database filters job, directory, type and status; everything the output guard can change (category, confidence, markers) is filtered after `SensitiveOutputGuard.Project`, so filters see what the caller sees.
- Directory sizes and file counts are rolled up along the parent chain from `file_nodes`, because `directory_nodes.total_size` holds the direct files only and `recursive_file_count` is not filled by the scan.
- Directory listings and the summary stream every file of the job once to count marked files per subtree (the name rules are code, not SQL).
- `sfo export --format jsonl` (`ExchangeExportService`) reads directories through the same listing and files through `SensitiveOutputGuard.Project`, so the exchange format shows what `dirs` and `files` show; `ExchangeImportService` checks every line against the embedded schema before it writes ([data-format.md](data-format.md)).

## Library review

`LibraryService` (Application/Library) answers `sfo library review` and `propose`
([library-review.md](library-review.md)). It reads only the database; nothing touches the judged folder.

- `LibraryTree.BuildAsync` builds the tree in memory from `IJobReadRepository.GetDirectoriesAsync` and `ILibraryRepository.StreamStructureFilesAsync` (name, size, type, date, markers; unbuffered) and rolls up subtree sums.
- `DumpDetector` marks device, computer and package dumps first; `LibraryRules` then runs the rules on the rest and bundles findings per parent. Word lists and exceptions come from `LibraryWords` (embedded `library-words.json`, extendable with `--words`).
- `LibraryFacts` turns the tree into the text the model sees (outline and findings, no file names). `ILibraryAdvisor` (`OllamaLibraryAdvisor`) asks the model with a JSON schema; `LibraryAdviceParser` drops unknown paths and codes. Answers are cached in `library_advice` by a hash of task, model and facts.
- `TargetProposer` builds the target structure from the rules or the model answer; `TargetStructureFile` writes, reads and validates it.
- `sfo scan --structure-only` stores `scan_jobs.structure_only`; `ScanEngine` and `ScopedRefreshService` then call `SensitiveFileRules.Apply` without a header probe, so no file is opened.

`LibraryTargetService` answers `sfo library show` and `match` ([library-match.md](library-match.md)), on top of the same tree and rules:

- `LibraryMap.Build` turns tree and findings into one entry per folder (role, period, naming habit, findings); dumps are one entry each. `LibraryMap.ToPatterns` writes the habits as a target file (`LibraryMatch:PatternsDirectory`, by default `library-patterns/` next to the database); a hand-edited file wins over the rules.
- The match unit (folder, file or bundle) is built from `IJobReadRepository`, `IBundleRepository` and the latest comparison (`IContentComparisonRepository.GetLatestWithLibraryAsync`); its time follows `EventGrouper.TimeOf`.
- `LibraryMatcher` scores existing folders and, when none fits, a new folder; it has no I/O and is tested on its own. The model is asked for folder purposes (task `map`), a new folder name (task `name`) and the content check (task `fit`, `IContentFitJudge`), through `ILibraryAdvisor` and the same `library_advice` cache. Folder descriptions come from an `IFolderDescriptionSource` (default `SampleFolderDescriptionSource`) and are stored in `folder_descriptions`.

## Model configuration flow

1. default settings come from `src/SmartFileOrganizer.Hosting/appsettings.json` (copied into every referencing app's output); provider, address and model name have their defaults in `ModelProviders` and `OllamaOptions`
2. user overrides are saved to the resolved settings file (see "File locations" above): provider, address, model and parallel calls under `Model`, the rest under `Ollama`; other values in the file are kept
3. `MainViewModel` can refresh the live model list from the server (`/v1/models` or `/api/tags`). A configured model that an OpenAI-compatible server does not list is not replaced by another one: the list may contain cloud models
4. the selected model, base URL, and `keep_alive` (Ollama only) are applied to subsequent requests
5. a warm-up action can preload the selected model (one short message, or an empty `/api/chat` request on Ollama)

## Key domain entities

### `ScanJob`
Tracks the lifecycle of a scan, including status, counters, and timing.

### `DirectoryNode`
Represents a directory in the scanned tree and stores summary/aggregation information.

### `FileNode`
Represents a scanned file, its metadata, and optional AI/user-derived enrichment.

### `FileClassification`
Stores the AI/heuristic classification result for a file.

### `UserOverride`
Stores a manual correction to category/target decisions. A category that differs from the model's answer is also kept as an `EvalCase`.

### `DirectoryOverride`
The verdict a person set for one directory (https://github.com/crack666/smart_file_organizer/issues/14), with an
optional retention value and note. Stored on its own in `directory_overrides`, never in `directory_verdicts`: every
reader (`DirectoryVerdictRepository`, the read commands, the views, the status counts, sampling) sees the corrected
verdict with the source `human`, the stored verdict of rule or model stays unchanged in `Replaced`, a new analysis
does not touch the correction, and removing it brings the old verdict back. It holds for the one directory; files
directly in it follow (`unit`/`system` skip the files without a result, other verdicts release them), results they
have stay; an open sample is dropped when the directory is not uniform any more (`DirectoryReviewService`).

### `EvalCase` and `EvalRun`
A correction kept as a test case with the evidence the model saw, and a stored evaluation run with model, prompt fingerprint, settings and report.

## Persistence model

SQLite is the local source of truth. It stores both operational state and review-related data so future resume/recovery flows are possible.

Important tables:

- `scan_jobs` — job lifecycle, counters, status, and the scan rules of the job (step 4: `rules_name`, `rules_source`, `rules_hash`, `rules_json`), role (`source`/`library`), `structure_only` (step 8)
- `directory_nodes` — scanned directories with heuristic metadata and stats; `dir_status = Error` for directories the scan could not read; `sensitive_markers` / `sensitive_rule` for skipped folders marked by their name (step 12); `analysis_skip` (step 18, see below)
- `file_nodes` — scanned files with metadata, type, AI status, rule-based sensitive markers (`sensitive_markers`, `sensitive_rule`) and the version of the file rules that ran (`sensitive_rules_version`, step 12); `analysis_skip` (step 18): `backed_up` when `sfo analyze --against` left the file or folder out because the stored comparison found it in the library. Such a file has status Skipped and no result; a folder gets no pre-assessment and no summary. Every run sets the column anew from the comparison it was given and releases the earlier marks first; rule markers are not touched (`BackedUpSkipService`)
- `ai_results` — Phase 2 per-file classification results, including model sensitive markers (`sensitive_markers`) and the evidence notes (`evidence`, step 7)
- `file_facts` — facts per file (step 7): `file_node_id`, `fact`, `value`, `source` (`metadata`, `rule`, `model`),
  `recorded_at`; one row per file and fact. Since Issue 37 also the description of the model (source `model`), no
  schema change. Codes are defined on the Domain enums `FileFactKey` and `FactSource` (`FileFactCodes.cs`)
- `file_decisions` — stage 2 per file (step 20): `file_node_id`, `job_id`, `worth` (`keep`, `disposable`, null),
  `certainty`, `rule`, `basis` (JSON list of key, value, source), `target_id`, `target_path`, `target_rule`,
  `target_basis`, `target_unresolved` (comma-separated placeholders), `target_library_job_id` (step 36: the library a
  person chose for the target), `decided_at`; replaced by every `sfo decide`,
  removed with the file
- `ai_directory_results` — Phase 1 pre-assessment + Phase 3 directory summaries (distinguished by `phase` column); `marked_inputs` (step 12) lists the marked files a model summary saw as their neutral line
- `directory_verdicts` — one verdict per directory (step 3): `verdict`, `source` (`rule`/`model`), `rule`,
  `purpose`, `retention`, `reason`, `unit_directory_node_id` (the directory that is the whole, for `unit`),
  `profile_json` (snake_case), `model_used`, `raw_response`, `judged_at`, `error`; either `verdict` or `error` is set;
  step 16 widens the check of `verdict` by `dump` and changes no stored row;
  `escalated_from` and `escalation_reason` when a sample raised the directory to `mixed` (step 6)
- `directory_samples` — one sample per uniform directory (step 6): `seed`, `state` (`open`, `confirmed`,
  `escalated`), `eligible_count`, `members_json` (file id, name, `role` = `stratum`/`size`/`date`/`anomaly`/`sensitive`,
  category, `deviates`, error), `max_deviation_share`, `majority_category`, `deviating_count`, `failed_count`,
  `deviation_share`, `inherited_count`, `inherited_confidence`, `reason`, `drawn_at`, `decided_at`
- `ai_results` columns of step 6: `origin` (`rule`, `model`, `inherited`, `human`, `agent`, `external`, since step 22
  `reused`; NULL for older rows, all judged by the model), `inherited_from_directory_node_id`, `keep_hint` (`temporary`,
  `worth_keeping`), `keep_reason`. File statuses `Deferred` (waits for its sample) and `Inherited` are new
- `ai_results` columns of step 10: `certainty` (`certain`, `likely`, `uncertain`, `review`; NULL for older rows),
  `attempts`, `previous_error`
- `result_checks` — one row per second check (step 10): `file_node_id`, `reasons` (comma-separated `CheckReason`
  codes), `outcome` (`agreed`, `disagreed`, `corrected`, `rule_wins`, `failed`, `skipped`), `rule_note`,
  `first_answer` and `second_answer` (JSON, snake_case: category, importance, confidence or null, summary, target,
  keep hint, markers, model, raw response, evidence, error), `checked_at`
- `user_overrides` — manual category/target corrections; `origin` (step 22): `human` (null for older rows) or `reused`
  for a correction carried over from the content store
- `directory_overrides` — a person's verdict per directory (step 35): `directory_node_id` (unique), `verdict`,
  `retention` (null: the one of rule or model stays), `note`, `overridden_at`; deleted with the directory, carried by
  path to the new job of `scan --refresh`
- `content_assessments` — the content store (step 22): `content_hash` (full SHA-256), `size`, `model`, `prompt_version`,
  `keep_hint_asked` (unique together), `category`, `importance`, `confidence`, `certainty`, `summary`, `keep_hint`,
  `keep_reason`, `sensitive_markers` (model markers), `facts_json` (description of stage 1 as code list), `created_at`,
  `last_used_at`, `use_count`; no job reference, kept when a job is deleted
- `content_corrections` — a person's category per content (step 22): `content_hash`, `size`, `category`, `note`,
  `corrected_at`; kept when a job is deleted
- `content_fingerprints` — sample checksum (`sample_hash`, stage 2 of the comparison and of `sfo duplicates`) and full SHA-256 per path, with the size and modification time (`last_write_ticks`) they belong to and the time the full checksum was computed (`full_hash_at`); shared by all jobs
- `comparisons` — one row per compared pair of source job and library job (`against_job_id` null: duplicates only), with `complete` and `error_count`
- `comparison_files` — per source file: `state` (`backed_up`, `new`, `differs`, `error`; null without library), `match_file_node_id`, `match_count`, `match_hash`, `match_verified_at`, `duplicate_group`, `error`
- `library_advice` — model answers of `sfo library` (step 8): `job_id`, `task` (`review`/`propose`; since
  https://github.com/crack666/smart_file_organizer/issues/25 also `map` for folder purposes and `name` for a new
  folder, no schema change; since https://github.com/crack666/smart_file_organizer/issues/56 also `fit` for the
  content check), `input_hash`, `model`, `created_at`, `content`, `raw_response`, `error`
- `folder_descriptions` — what a library folder shows, for the content check of `sfo library match` (step 24):
  `job_id` (the library job), `relative_path`, `source` (`sample`/`external`), `sample_json` (the sampled files),
  `facts_json` (counted description values), `sampled`, `described`, `model`, `described_at`; one row per job,
  folder and source
- `eval_cases` — test cases from corrections (step 9): `kind`, `origin`, `job_id`, `file_node_id`,
  `subject_path`, `relative_path`, `expected`, `observed`, `observed_model`, `sensitive_markers`,
  `evidence_json` (what the model saw; `NULL` for sensitive files), `created_at`, `updated_at`; one
  row per kind, job and path. Local only, never exported ([evaluation.md](evaluation.md))
- `eval_runs` — stored evaluation runs (step 9): `mode`, `subject`, `job_id`, `model`, `stub`,
  `prompt_fingerprint`, `app_version`, `settings_json`, `report_json`, start and end
- `bundles` — one row per bundle (step 11): `job_id`, `parent_bundle_id`, `kind` (`dump`, `dump_keep`, `dump_noise`,
  `folder`, `event`, `scattered`), `origin`, `part`, `root_path`, `root_directory_node_id`, `suggested_name`,
  `styled_name` (empty; names in the library's style come per match from `sfo library match`), `first_time`/`last_time` (local wall-clock time), `time_source`,
  `file_count`, `total_bytes`, `directory_count`, `empty_directory_count`, `reason`, `facts_json`, `built_at`
- `bundle_files` — the bundle each file belongs to directly (step 11); a file is in at most one
- `bundle_builds` — per job the last build (step 11): `built_at`, `settings_json`, `stats_json` (with and without dumps).
  Bundles of a job are dropped with a rescan of one of its directories and with the job
- `finding_decisions` — decisions about findings (step 14): `job_id`, `finding_key`, `kind`, `state` (`accepted`,
  `rejected`, `wrong`; no row means open), `origin` (`human`, `agent`), `note`, `decided_at`, `snapshot_json`.
  Findings themselves are computed when read; deleted with the job
- `finding_targets` — the target match of `sfo findings targets` per finding (step 26): `job_id`, `finding_key`,
  `input_hash` (files, their description facts and the libraries the match rested on), `status`
  (`FindingTargetStatus`), `library_job_id`, `path`, `relative_path`, `certainty`, `content_check`, `content_status`
  (`ContentCheckStatus`), `reason`, `same_content_files`, `with_model`, `model`, `matched_at`, `decided_by` (step 32:
  `rules`, `local_model`, `controller`); one row per job and key. Read by the findings while `input_hash` still fits,
  a row of the controller always; deleted with the job
- `finding_target_parts` — one row per part of a `split` finding target (step 31): `job_id`, `finding_key`, `part_index`,
  `file_ids` (JSON list), `label`, its own `status`, place, `certainty`, `content_check`, `reason`, and `decided_by`
  (step 32). Deleted with its target and with the job
- `plans` — one row per plan (step 23): `job_id`, `created_at`, `libraries` (JSON list of library job ids), `notes`
  (JSON list). Deleted with the job
- `plan_actions` — the actions of a plan (step 23, kind `discard` since step 34): `plan_id`, `finding_key`, `finding_kind` (`none` since step 37: added by `sfo plan add`), `unit`, `source_kind`
  (`file`, `folder`), `source_path`, `relative_path`, `file_node_id` and `directory_node_id` (null after a rescan),
  `files`, `bytes`, `kind` and `recommended` (`PlanActionKind` codes), `target_path`, `library_job_id` (null when that
  library job is deleted), `reason`, `note`, `origin` (`rule`, `model`, `agent`, `human`), `state` (`proposed`,
  `approved`, `rejected`, `verified` since step 25, `executed`, `failed`, `undone`), `sensitive`, `single_decision`,
  `decided_by`, `decided_at`, `updated_at`
- `plan_steps` — the journal of the execution (step 25): `plan_id`, `action_id`, `kind` (`PlanStepKind`), `state`
  (`started`, `done`, `failed`), `source_path`, `target_path`, `hold_path`, `bytes`, `hash` (full SHA-256 the step was
  checked with), `detail`, `started_at`, `finished_at`. Deleted with the plan and with the job; deleting the job does
  not touch the hold folder, so held originals then have to be put back by hand
- `scan_jobs.keep_source` (step 25): 1 when the person set "leave the source untouched" for the job
- `places` — known places (step 27): `root_path` (unique), `role`, `volume_label`, `volume_id`, `volume_format`,
  `last_job_id` (moved to the newest other job of the root when the job is deleted, else null), `last_scan_at`,
  `files`, `bytes`, `first_seen_at`. Outlives its jobs on purpose
- `moves` — the move history (step 27): `plan_id`, `action_id`, `source_path`, `target_path`, `hash`, `bytes`,
  `moved_at`, `returned_at`, `purged_at`. No job reference; outlives jobs and plans on purpose, so `sfo where` still
  answers after a job is deleted
- `scan_changes` — what a refresh found (step 27): `job_id`, `previous_job_id` (null when that job is deleted),
  `full_path`, `change` (`FileChange`), `size`, `target_path`, `plan_id`, `moved_at`. Deleted with the job
- `notice_entries` — entries of move notices a scan found (step 27): `job_id`, `notice_path`, `source_path`,
  `target_path`, `plan_id`, `moved_at`. Deleted with the job
- `library_entries` — what an executed plan wrote into a library job's holding (step 30): `plan_id`, `action_id`,
  `step_id`, `library_job_id`, `target_path`, `file_node_id` (null once the undo removed an added row), `node_added`,
  `comparison_id`, `source_file_node_id`, `had_row` and the `prev_` columns of the comparison row before, `recorded_at`,
  `undone_at`. Deleted with the plan and with either job
- `model_server_waits` — at most one row per job while an analysis waits for the model server (step 17):
  `job_id`, `since`, `checked_at` (last probe), `cause` (`ModelServerFailure` code). Removed when the server
  answers again or the run ends; a row whose `checked_at` stopped moving belongs to a killed run. Deleted with the job
- `db_version` — one row per applied schema step (`version`, `applied_at`)

## Schema migrations

The schema is built from numbered steps in `src/SmartFileOrganizer.Infrastructure/Persistence/Migrations/`. `DatabaseContext.InitializeAsync` sets `journal_mode=WAL` (not allowed inside a transaction) and then runs `SchemaMigrator`.

Every connection `DatabaseContext.CreateConnection` hands out enforces foreign keys (`Foreign Keys=True` in the
connection string runs `PRAGMA foreign_keys=ON` on each open; the pragma applies to one connection only). The migrator
switches them off while it applies steps, because older steps rebuild tables by copying rows, and on again afterwards.

Deleting a job (`ScanJobRepository.DeleteAsync`) removes every row that belongs to it, children before parents, in one
transaction: files, folders, links, results, overrides, facts, checks, samples, verdicts, directory summaries,
comparisons (as source and as library), bundles, finding decisions, plans with their actions and journal, model-server waits and
library advice; actions of other plans lose their reference to the job as library, and to its files and folders. Test cases
(`eval_cases`) and evaluation runs (`eval_runs`) are kept and lose only their job and file reference;
`content_fingerprints` belongs to paths, not jobs, and the content store (`content_assessments`, `content_corrections`)
to content: it is kept on purpose, so the next disk with the same content is not judged again. `DatabaseIntegrityTests`
seeds a row in every table and fails when a
new table is not covered.

- The current version is `MAX(version)` in `db_version`.
- Each pending step runs in its own transaction together with its `db_version` row; a failing step leaves the database at the previous version.
- A database created before migrations existed has the step-1 tables but no `db_version` row; it is recorded as version 1 without re-running step 1.
- A database whose version is higher than the newest step in the build is refused.

### Adding a step

1. Add one file `Migrations/M000N_ShortName.cs` with a class implementing `ISchemaMigration`, or deriving from `SqlSchemaMigration` when plain SQL is enough. `Version` is `N`.
2. Take the next free number on `master`. Steps are discovered by reflection, so no shared list is edited.
3. Versions must be exactly `1..N`. If two branches picked the same number, startup and `SchemaMigrationTests` fail with a "Duplicate schema migration versions" message; the branch merged second renumbers its step (file name and `Version`).
4. Never change a step that has been merged; add a new one. Step 1 (`M0001_InitialSchema`) is the schema as it existed before migrations. Step 2 (`M0002_SensitiveMarkers`) adds the sensitive-marker columns. Step 3 (`M0003_DirectoryVerdicts`) adds `directory_verdicts`. Step 4 (`M0004_ScanJobRules`) adds the scan rules of a job. Step 5 (`M0005_ContentComparison`) adds the comparison with the library. Step 6 (`M0006_DirectorySamples`) adds `directory_samples`, the escalation columns and the origin and keep-hint columns of `ai_results`; its new codes are English. Step 7 (`M0007_FileFacts`) adds `file_facts` and `ai_results.evidence`. Step 8 (`M0008_LibraryReview`) adds `scan_jobs.structure_only` and `library_advice`. Step 9 (`M0009_Evaluation`) adds `eval_cases` and `eval_runs`. Step 10 (`M0010_ResultChecks`) adds certainty, attempts and previous error to `ai_results` and the table `result_checks`. Step 11 (`M0011_Bundles`) adds `bundles`, `bundle_files` and `bundle_builds`. Step 12 (`M0012_SensitiveGaps`) adds the markers of skipped folders, the rule version per file and the marked inputs of directory summaries. Step 13 (`M0013_EnglishCodes`) switches the German codes of steps 2 and 3 to the English codes of [glossary.md](glossary.md): it rebuilds `directory_verdicts` (its CHECK constraints named the old codes), rewrites marker lists token by token, and the texts the program wrote from codes (keep reason, container reason, profile hint, `dominant_type` of the pre-assessment, stored check answers, stored evaluation reports); raw model answers stay as received. The old codes are spelled out in that step, and in step 3, and nowhere else in code. Step 14 (`M0014_FindingDecisions`) adds `finding_decisions`. Step 15 (`M0015_LinksAndReadErrors`) adds the link kind and target of folders, the cause of read errors of folders and files, and `file_links` for files that are links (https://github.com/crack666/smart_file_organizer/issues/57). Step 16 (`M0016_DumpVerdict`) copies `directory_verdicts` once to widen its CHECK by the verdict `dump` (https://github.com/crack666/smart_file_organizer/issues/59). Step 17 (`M0017_ModelServerWaits`) adds `model_server_waits` (https://github.com/crack666/smart_file_organizer/issues/63). Step 18 (`M0018_AnalysisSkip`) adds `analysis_skip` to files and folders (https://github.com/crack666/smart_file_organizer/issues/42). Step 19 (`M0019_OrphanRows`) removes rows whose job, file or folder no longer exists, left behind by job deletions before the deletion covered every table; optional references to a missing row become NULL, test cases and evaluation runs are kept. Step 20 (`M0020_FileDecisions`) adds `file_decisions`; results and facts stored before stay as they are and are decided without a new analysis. Step 21 (`M0021_ComparisonRuns`) adds `comparisons.run_id`, which groups the comparisons of one run against several libraries; a comparison stored before is its own run. Step 22 (`M0022_ContentStore`) adds `content_assessments`, `content_corrections` and `user_overrides.origin`, and copies `ai_results` once to widen the CHECK of `origin` by `reused` (SQLite cannot change a constraint in place; the copy takes the table definition from `sqlite_master`, so every column and row stays). Step 23 (`M0023_Plans`) adds `plans` and `plan_actions`. Step 24 (`M0024_FolderDescriptions`) adds `folder_descriptions`, what a few files of a library folder show, per library job, folder and description source (https://github.com/crack666/smart_file_organizer/issues/56). Step 25 (`M0025_PlanExecution`) copies `plan_actions` once to widen the CHECK of `state` by `verified`, adds `scan_jobs.keep_source` and the journal `plan_steps` (https://github.com/crack666/smart_file_organizer/issues/12). Step 26 (`M0026_FindingTargets`) adds `finding_targets`, the stored target match per finding (https://github.com/crack666/smart_file_organizer/issues/83). Step 27 (`M0027_Places`) adds `places`, `moves`, `scan_changes` and `notice_entries`, and copies `plan_steps` once to widen the CHECK of `kind` by `notice` (https://github.com/crack666/smart_file_organizer/issues/86). Step 28 (`M0028_FindingTargetNoTarget`) copies `finding_targets` once to widen the CHECK of its status by `no_target` (https://github.com/crack666/smart_file_organizer/issues/85). Step 29 (`M0029_SampleChecksum`) renames `content_fingerprints.head_tail_hash` to `sample_hash` and clears it for files above 128 KiB, whose value was computed the old way (https://github.com/crack666/smart_file_organizer/issues/87). Step 30 (`M0030_LibraryEntries`) adds `library_entries`, what an executed plan wrote into the holding of a library job (https://github.com/crack666/smart_file_organizer/issues/86). Step 31 (`M0031_FindingTargetParts`) copies `finding_targets` once to widen the CHECK of its status by `split` and `excluded` and adds `finding_target_parts` (https://github.com/crack666/smart_file_organizer/issues/85). Step 32 (`M0032_TargetDecisions`) copies `finding_targets` and `finding_target_parts` once to widen the CHECK of the status by `inbox` and to add `decided_by` (`rules`, `local_model`, `controller`; rows before are `local_model` when `with_model` was set, else `rules`) (https://github.com/crack666/smart_file_organizer/issues/95). Step 33 (`M0033_FactCertainty`) adds `file_facts.certainty` (https://github.com/crack666/smart_file_organizer/issues/103; until 14.11.2026 this list ended at step 32). Step 34 (`M0034_DiscardKind`) copies `plan_actions` once to widen the CHECK of `kind` and `recommended` by `discard` (https://github.com/crack666/smart_file_organizer/issues/105). Step 35 (`M0035_DirectoryOverrides`) adds `directory_overrides`, a person's verdict per directory (https://github.com/crack666/smart_file_organizer/issues/14; until 24.11.2026 this list ended at step 34). Step 36 (`M0036_DecisionLibrary`) adds `file_decisions.target_library_job_id`, the library a person chose for the targets of `sfo decide` (https://github.com/crack666/smart_file_organizer/issues/71). Step 37 (`M0037_AddedPlanActions`) copies `plan_actions` once to widen the CHECK of `finding_kind` by `none` (https://github.com/crack666/smart_file_organizer/issues/136).
5. Do not put `PRAGMA journal_mode` or other transaction-incompatible statements in a step.

The views `v_files` and `v_directories` ([data-format.md](data-format.md#reading-the-database),
https://github.com/crack666/smart_file_organizer/issues/34) are not steps: `ExchangeViews` builds them from the enums,
`SchemaMigrator` drops them before it applies a step (a step that copies a table and renames it back would fail on a
view naming the table), and `DatabaseContext.InitializeAsync` writes them again when their stored text differs. A step
that renames or removes a column the views read changes `ExchangeViews` in the same commit; its columns are only
appended to.

## Architectural rules

- views contain no business logic
- view models contain no SQL and no direct filesystem traversal
- repositories encapsulate storage access
- external systems (filesystem, Ollama) are abstracted behind interfaces
- long-running work must remain off the UI thread
- large scans should process iteratively and in batches

## Extension points

The current architecture leaves room for:

- richer review workflows
- more complete multimodal document understanding (multi-page PDF, OCR, Office formats)
- additional preview providers
- more advanced AI pipelines
- storage analytics and treemap visualization
