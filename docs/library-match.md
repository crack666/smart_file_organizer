# Library match: the existing order as a target

`sfo library show` reads the target map of a library: what each folder is for, how its
subfolders are named, which period it covers and where its order is weak. `sfo library match`
uses that map to name the best existing folders for a part of a source (a folder, a file or a
bundle), each with reasons and a certainty, and proposes a new folder in the library's style
when nothing fits. Issue: https://github.com/crack666/smart_file_organizer/issues/25

Both commands only read. No file in the source or the library is moved, renamed or written;
the proposals are data for the plan (https://github.com/crack666/smart_file_organizer/issues/11).
The only file written is the patterns file next to the database (below); the database gets the
folder descriptions of the content check (`folder_descriptions`) and the model's answers.
`sfo findings targets` runs the same match for every finding and stores its answer per finding
([below](#for-every-finding-sfo-findings-targets)).

The rule part is complete without a model (`--no-model`). The model, when used, is asked for
three things: a purpose for the upper folders (`show`), a name for a new folder when the rules
cannot complete it, and whether the content of the unit fits each candidate folder (`match`,
below). The first two get folder names, counters and patterns only. For the content check, a few
files of each candidate folder are described with the same call `sfo analyze` uses for a file
(it reads the file); the comparison itself gets only these descriptions. Answers are cached in
`library_advice` like those of `library review`.

## The map

Built in memory from a completed library job (best scanned with `--structure-only`) and the
findings of [library-review.md](library-review.md). Per folder:

| Field | Meaning |
|---|---|
| `role` | `occasion`, `time`, `collection`, `topic`, `document_type`, `media_title`, `project`, `catch_all`, `mixed` or `dump` (codes of `FolderRole`, shared with `library review`). |
| `children_role` | For a collection: the role most of its subfolders have (at least `RoleShare`). |
| `purpose` | One sentence from the rules, or from the model (`purpose_source`). |
| `files`, `bytes`, `by_file_type` | Live sums of the subtree, dumps not counted. |
| `period` | First and last file time with its source. A library has no capture dates (it is scanned without opening files), so the time is the date in the file name, else the modification time. |
| `name_period` | The year, month or day in the folder's own name. |
| `children_pattern` | How the subfolders are named (`{occasion} {year}`, `{year}`, `{date} {occasion}`, ...), with count and examples. |
| `pattern` | The effective habit: the hand-edited pattern if there is one, else `children_pattern`. |
| `findings`, `weak` | Structure-review findings at this folder (sensitive locations and dominant files are left out). |
| `dump_kind` | For a dump: `device`, `computer`, `package`; its inside is one entry. |
| `closed`, `closed_at` | A closed unit (below): `program`, `technical`, `single_title` or `unit`, and the folder that makes it one (itself or the closed folder above it). |

Roles, in this order:

1. `dump` for dumps found by the review.
2. `catch_all` for placeholder names (`Sonstiges`, `New folder`, `misc`, ...).
3. `time` for a name that is only a year or a year and month.
4. `collection` when at least two subfolders with content have meaningful names (or are
   year folders) and the folder's own files are at most half of its subtree.
5. `topic` for a folder with no files.
6. `occasion` when photos and videos make up at least `RoleShare` and the name is not generic.
7. `document_type`, `media_title`, `project` (software share at least half, or unit markers),
   `mixed`, else `topic`. A single title (below) is `media_title` before step 6: a film folder is
   a title, not an occasion.

**Closed units** (https://github.com/crack666/smart_file_organizer/issues/85). Some folders belong
together as they are and take no loose files of another kind: no unit goes into them, and they are
never the parent of a new folder. Everything below a closed folder is closed too (`closed_at` names
the top one). Codes of `ClosedUnitKind` ([glossary.md](glossary.md#closed-unit-in-a-library-closedunitkind)):

| `closed` | When |
|---|---|
| `unit` | The structure review judged the folder a unit. |
| `program` | A program or project tree: role `project`, or at least 3 files with a software share of at least half, with files of its own (or no subfolders); or unit markers. Since the second round of Issue 85 also a game or program folder: a program directly in it (`.exe`, `.app`, ...) and nothing below it named like own recordings (`IMG_`, `DSC`, `VID_`, a date). |
| `technical` | The name is a technical one of the word file (`technical_names`: `cache`, `thumbs`, `css`, `assets`, `bin`, `logs`, ...). |
| `single_title` | The folder of one film or episode: one or two videos with at most 12 files, a video of its own, the rest companions (subtitles, `.nfo`, poster, fanart, folder or cover pictures), subfolders only technical or common ones, and a title name (`Title (2009)`, `S01E02`) or a companion. |

Only a kept-whole unit of the same name may still go into a closed folder (the same film under its
own name).

## `match`: signals and certainty

A match unit is a source folder, a single file or a bundle of `sfo bundles build`. The unit's
time comes from the bundle logic (capture date if analysed, else date in the name, else
modification time), its comparison states and the library folders that already hold the same
content from the latest `sfo compare`.

**Kept whole.** A named source folder (not generic, not a placeholder, not the scan root), and
every `folder` or `dump` bundle, keeps its name and is placed as a whole: it is only offered
`into_existing` a library folder of the same name (same letters, same years), or `as_subfolder`
of a folder with children. It is never renamed and never split. All other units (loose
files, generic folders like `DCIM/100CANON`, events) go `into_existing` folders that hold
files directly.

Signals:

| Signal | Into a folder | As a subfolder | Strong when |
|---|---|---|---|
| `content_neighbours` | 0.40 | 0.35 | at least `MinContentShare` of the unit's files already lie in the folder or below it with the same content; full value at `FullContentShare` |
| `period` | 0.25 | 0.10 | the unit's reliable time overlaps the folder's file period, or a day or month in its name (`PeriodToleranceDays`). A year in the name agrees weakly (0.5), the same file year weaker (0.3). As a subfolder: inside a year folder, or within the years of the neighbours (±1) |
| `name` | 0.20 | 0.10 | at least `MinNameShare` of the unit's meaningful words are in the folder's name (prefix of 4 letters, or one letter apart from 5), and at least two of them. Everyday words of the word file (`common_words`: `neu`, `film`, `sommer`, `home`, ...) do not count, a single word never agrees, and into a folder the name counts only when another signal agrees too (Issue 85). A kept-whole unit compares its whole name as before. As a subfolder: the unit's name follows the habit of its new neighbours |
| `file_type` | 0.15 | 0.15 | never strong; agrees when the unit's main kind of files is at least half of the folder |
| `siblings` | | 0.30 | at least `MinSiblingShare` of the subfolders have the unit's role (for dated loose files, year folders count) |

| `content_fit` | 0.40 | 0.40 | the content check (below) says the unit's content fits the folder's; only for checked candidates |

The score is the weighted sum. Time, name and file type say only that a folder *could* fit:
two occasions of the same week share the period and the type. Certainty therefore needs content,
either the same files already at the target or a content check that fits
(https://github.com/crack666/smart_file_organizer/issues/56):

- `review`: any signal contradicts. The period contradicts when both periods are known and
  apart and the folder is bound to its time (an occasion, a year, a date in its name); the file
  type contradicts when under 10 % of a folder with at least 3 files is of the unit's kind.
  A kept-whole folder whose content already lies in a differently named folder at that place is
  also `review`.
- `certain`: same content plus one more strong signal or a fitting content check; or a fitting
  content check plus a strong period.
- `likely`: same content plus the file type agreeing; or a fitting content check plus another
  strong signal or the file type agreeing.
- `uncertain`: everything else, in particular period, name and type without content. No
  proposal without content is better than `uncertain`.

**Rather no target than a wrong one** (https://github.com/crack666/smart_file_organizer/issues/85).
With `RequireContent` (default on), an existing folder into which loose files would go is only a
candidate when content confirms it: the same files already lie there (`content_neighbours`
strong) or the content check says `fits`. A kept-whole unit and a new subfolder do not need it.
The others are listed under `unconfirmed` with their reason, and the answer is a new folder in the
library that holds this kind of content: own recordings (pictures and videos outside single titles),
films and episodes, documents, audio, archives or software. The new folder's reason names the
unconfirmed folder ("fits by time, name or kind of files only, and no content confirms it"). When the
library holds less than `MinLibraryKindShare` of this kind (photos and a library of papers only), a
new folder there would be a guess as well: the answer is `no_target` with that reason, and no folder
at all. With several libraries the new folder goes into the one with the highest share of the kind.

When the runner-up scores within `Margin` of the best, the best drops one level: two places
fit about equally well and a person decides. The runner-up may lie in another library. Candidates below `MinScore` are dropped.

Every proposal carries `reason`, one sentence a person can check, built from the agreeing
signals, plus the full `signals` list. A checked candidate names both descriptions
("the content fits: snowy slope, skiing, holiday; the folder shows ..."); an unchecked one says
why not ("the content was not checked (no model asked)").

## Content check

Run by `match` per library, after the scores and before the certainty:

1. **The unit's description.** Built from the description facts of `sfo analyze` (scene,
   activity, setting, season, occasion, people, document kind, issuer, year; see
   [glossary.md](glossary.md#fact-key-filefactkey)) of up to `UnitSampleSize` of its files, spread
   over its time. Counted values, the most frequent first; nothing is stored. A unit whose files
   are not described yet is not checked (`no_description`): `sfo analyze` describes them.
2. **The candidates.** Those that reach `MinScore` on time, name and type, at most
   `MaxContentCandidates`, the best first.
3. **The folder's description.** From a folder description source. The default (`sample`) takes
   up to `FolderSampleSize` pictures and videos (for a media folder) or documents, spread over
   time, never a file marked sensitive, and describes them with the model unless a stored
   description of that file exists. The result is stored in `folder_descriptions` per library job,
   folder and source and read again on the next match; `--refresh` describes again. The source is
   an interface (`IFolderDescriptionSource`): an external one (a photo manager that already
   describes the library, found by checksum) can be registered before the sample and wins when
   it has an answer (`source: external`).
4. **The comparison.** One short model call per unit and library: the unit's description and one
   line per candidate (`id | placement | folder | period | description`); the fixed instructions
   are the system message, the answer is limited to a short JSON list of
   `{id, fit, shared, shared_kind, reason}` with `fit` one of `fits`, `contradicts`, `unclear`. Unknown ids and codes
   are dropped. **A fit needs a concrete shared feature** (Issue 85): `shared` names it (this birthday, this lake,
   skiing, the issuer) and `shared_kind` says what it is (`occasion`, `person`, `place`, `topic`, `issuer`, `none`;
   [glossary.md](glossary.md#kind-of-a-shared-feature-sharedfeaturekind)). After the answer the rules turn a `fits`
   without such a feature, or with only general ones (indoor, everyday, a season, people; `general_features` of the
   word file), into `unclear`. The second real run had a folder of one person "fit" photos that shared only
   "everyday, indoor, winter" with it.
5. **The result.** `fits` adds the signal `content_fit`. `contradicts` drops the candidate (it is
   listed under `rejected` with the reason), unless the same files already lie there. `unclear`
   leaves it unchanged, which caps it at `uncertain` without the same files.

When every candidate is dropped, the new folder is proposed, and its reason names the folder
that fit only by time or name. Without a model (`--no-model`, model server not reachable, no
description) nothing is checked, `content_check.status` says why and a note says that without the
same files at the target no existing folder is proposed.

| `content_check.status` | Meaning |
|---|---|
| `checked` | The model compared the candidates. |
| `no_model` | `--no-model`, or no comparison is configured. |
| `unavailable` | The model server does not answer. |
| `no_description` | The unit's files are not described yet. |
| `no_candidates` | No candidate reached `MinScore`; nothing to compare. |
| `failed` | The model call failed or its answer did not parse. |

In `sfo eval --stub` the comparison runs on fixed rules (`description-rules`: other occasion,
document kind or issuer contradicts; shared scene or activity words that are no general ones, or the same occasion and
season, fit and name that feature), so the measurement runs without a model ([evaluation.md](evaluation.md)).

## Units that are no unit: matched part by part

Before the unit is described, `match` checks whether its files belong together by content (Issue 85). Two files
belong together when they share a concrete feature (a word of the scene or activity of four letters or more that is
no general or stop word, or the same issuer), or when they were taken within `UnitGapHours` of each other and one of
them is not described or both show the same occasion that is no general one. When this gives two or more groups with
described files, the unit is **split**: the mixture as a whole gets no target (`no_target` names the parts), and each
part, up to `MaxUnitParts`, the largest first, is matched on its own, with its own content check and new folder.
`parts` in the output lists them (files, label, examples, status, destination, certainty, reason); parts beyond the
limit say they were not matched. A kept-whole folder is never split, and files nobody described never split a unit:
without a description nothing says they differ.

## Left out on purpose: system clutter and unclear worth

Files that mostly (at least half) lie in a folder the analysis judged `system` (account pictures, templates of a
program), or in a folder judged as a whole (`uniform`, `unit`) whose retention is `review`, are not matched: the
answer has no candidate and no new folder, and `excluded` names the reason (Issue 85). No model is asked. A mixed
folder does not count: the analysis gives almost every mixed folder `review`. `MatchUnclearWorth` matches them anyway.

## Weak places

When the target or the parent of a new folder has review findings, `weak_place` lists them and
the certainty is capped: a high-impact finding (placeholder name, files that do not fit the
name) means `review`; a medium one caps at `uncertain`. Findings about how neighbours are named
only count as a note for a folder that keeps its own name, and cap a new folder's name at
`uncertain`, since the habit to copy is unclear. A catch-all folder is offered at most as a
weak place, so the match does not continue a weak order blindly.

## No fitting target: a new folder

When no candidate reaches `MinScore`, `new_folder` names a parent and a name:

- The parent is the folder whose subfolders are most like the unit (siblings, type, period),
  with 0.10 off for parents whose subfolders are named in several ways. Since Issue 85 it needs
  **agreeing siblings**: a level where the library itself keeps folders like the unit side by side
  (occasions next to occasions); the root only when its own subfolders agree. Never a closed unit,
  a catch-all, or foreign material: a folder named like `foreign_names` of the word file (films,
  series, downloads, games, programs, wallpapers, ...) or anything below one. Without such a level
  there is no new folder, and `no_target` says so; until 14.11.2026 the root was taken, or a parent
  where only the file type agreed.
- A folder with a program directly in it (`.exe`, `.app`, ...) and nothing below it that looks like
  own recordings (`IMG_`, `DSC`, `VID_`, a date as name) is a game or program folder: closed
  (`program`), so neither it nor its subfolders take own pictures (Issue 85).
- A kept-whole unit keeps its name. Other units get the parent's pattern filled from what is
  known: `{year}`, `{date}`, `{month}` from the unit's period, `{occasion}`/`{name}` from a
  meaningful source name (no placeholder, no storage word, no foreign name, no random string such
  as `c7e2a9f4`; a folder under a random string is not kept whole either). What is not known stays
  as a placeholder (`{occasion} 2021`) and `name_complete` is `false`. A name that exists at the
  parent gets a number.
- **The name comes from the content** (Issue 85). When the name stays incomplete and the files are
  not described, nothing can name the folder: there is no new folder and `no_target` says so
  (`sfo analyze` describes the files). Described files go to the model with the neighbours' names,
  the pattern, the unit's counters and what the files show (scene, activity, occasion, ...). Its
  answer is refused when it holds a placeholder or an invalid character, is longer than 80
  characters, repeats a neighbour, lacks the unit's year, is a random string or is a storage word
  (`Neuer Ordner`, `Downloads`, ...). Without a model the incomplete name stays (`no_model`).
- The certainty is `uncertain` beside fitting siblings, otherwise `review`, capped by a weak
  parent.

## Without a library

When the source has no comparison and no completed library job exists, `match` returns exit
code 0 with `status: "no_library"`, a message that no permanent storage is known and how to make
one (`sfo scan <path> --role library`, or `sfo library propose` for a structure from scratch), and
no proposals. There is no fallback target: never a folder of the user profile (Videos, Pictures,
Documents) or of the system drive, which is often short of room and no safe storage. Which
libraries are used: `--against` (repeatable), else those of the latest comparison, else the newest
completed library job (with a note).

## A library that cannot be read

Before anything is compared, `match` and `findings targets` check that every library root can be
read (it exists, and one entry of it can be listed). A share that is not connected, a drive that is
not plugged in or a root without access ends the command with `library_unreachable`, naming each
library, its root and the problem; nothing is stored (Issue 85). The map of a scan would otherwise
answer silently from an old state. `sfo doctor` runs the same check for every completed library
job.

## Several libraries

A permanent storage often has several roots: separate shares for photos, videos and documents,
each scanned as its own library job (https://github.com/crack666/smart_file_organizer/issues/74).
`sfo compare <source> --against <a> --against <b>` compares with all of them; a file is
`backed_up` as soon as one holds it, and the result names which. The comparisons of one run are
read together by the later steps.

`match` with several libraries builds the map of each and matches the unit against each on its
own, with the joined comparison (the signal `content_neighbours` sees the content in every root).
The candidates of all libraries are listed by score; on a tie the library named first wins. Each
proposal carries `library_job_id`, and its `destination` lies inside that library's root. Only
when no library has a fitting folder is a new folder proposed: the one of the library whose
proposal is most certain (first named on a tie), named by the model in that library's style if
the rules cannot complete the name. The `Margin` rule counts over all libraries: the best place drops
one level when the next best lies within it, whichever library that is in, and the reason names the
folder and its library (`... in library job 9 fits almost as well`). The same folder seen by two
libraries, one root inside the other, is no second place. The places of `misplaced` findings follow the
same rule. (Until 25.11.2026 the margin was applied within each library only, so two folders of two
libraries that fit equally well were both `certain`; Issue 71.)

## For every finding: `sfo findings targets`

`match` answers for one folder, file or bundle at a time. `sfo findings targets <job>`
(https://github.com/crack666/smart_file_organizer/issues/83) runs the same match for every open or accepted finding that
should move (`not_backed_up`, `in_noise`, `misplaced`), so the findings and the plan know where each goes. Nothing of
the match is built a second time: the unit is exactly the files of the finding (`LibraryMatchQuery.Files`); a named
folder or a device copy also gives its path, so it is kept whole under its name as with `--bundle`; all other findings
are placed as loose files. The libraries are those of the comparison. Since Issue 95 the run uses the rules alone
unless `--local-model` is given: then the content check, the new folder and its name by the model work as above;
without it, as `match --no-model` (no existing folder without the same files there).

Per finding one answer is stored in `finding_targets` (step 26):

1. the best existing folder of all libraries (`existing_folder`; `new_folder` when a named folder becomes a new subfolder of it), with its certainty, reason and content check;
2. else a new folder whose name is complete (`new_folder`), in the library that holds this kind of content (above);
3. else no target, with the reason: `no_target` (no library holds this kind of content, no level keeps such folders
   side by side, or nothing names a new folder, so a new folder would be a guess; step 28, Issue 85), `no_model` (a
   new folder needs a name the rules cannot complete and no model was used or reachable), `content_unclear` (no
   candidate, and the files are not described), `no_fitting_folder` (anything else);
4. `excluded`: left out on purpose (system clutter, worth unclear; above), with the reason;
5. `split`: the files do not belong together by content. The finding as a whole has no target; each part is stored
   in `finding_target_parts` (step 31) with its files and its own answer (one of 1 to 4), and shown under
   `target_parts`. `sfo plan create` moves each file with its part: files of a part without a place stay, and a
   whole-folder move is never made for a folder whose files lie in several parts.

**Files nobody described** (Issue 85). When no file of a finding carries a description yet, the match describes up to
6 of its pictures and documents itself (spread over their time, never a marked file) with the same model call as
`sfo analyze`, and keeps the description facts next to the facts the file has; the call counts as `classification`.
The input hash is then taken from the new facts, so a second run asks nothing again. With `--no-model`, or when a file
of the finding is described already, nothing is asked.

Since Issue 85 an existing folder is only stored when content confirms it (`RequireContent` above); without a model
that means the same files already lie there. A library that cannot be read ends the run with `library_unreachable`
before any answer is stored.

The answer belongs to an input hash of the finding's file ids, their description facts and the library ids. The findings
read it back only while that hash is still the finding's own; otherwise the finding is `not_matched` again. A second
run keeps every stored answer with an unchanged hash and asks the model nothing (measured by
`FindingTargetsCommandTests`, 14.11.2026: no further `fit` question, no further folder sample), unless this run may ask
the model and the stored one could not. Answers are stored as they come, so a run cut off goes on where it stopped.
Sensitive findings are never matched and never get a target. Model calls are counted in `model_calls`
(`content_fit`, `folder_name`, and `classification` for describing a sampled library file). Codes:
[glossary.md](glossary.md#target-match-of-a-finding-findingtargetstatus); command: [cli.md](cli.md#sfo-findings-targets-job).

## The controller decides: candidates and placed targets

The local model proved unfit for the judgement (Issue 95): it took general features (indoor, a person, a season) for a
fit and named new folders after a file name. The judgement therefore lies with a controlling model outside sfo:

- `sfo findings candidates <job>` lists, per finding and per part of a mixed one, the candidates of the rules
  (`LibraryMatcher.Preselect`, the same ranking as above, over all libraries) with what each folder holds and its
  stored description, plus where the rules would put a new folder. No model call, nothing described ahead.
- `sfo library folder` shows one folder; `sfo library describe` lets the local model describe one folder on demand
  (stored in `folder_descriptions` like the samples of the content check, so `--local-model` runs reuse it).
- `sfo findings place` records the decision: `existing_folder`, `new_folder`, `inbox` or `no_target`, with a reason,
  `decided_by` `controller`. It is checked like a plan target, all or nothing per call, and no later run replaces it.

The inbox is a folder of the library for files without a fitting home (`InboxFolder`, default `_Inbox`, per library
`Inboxes`), one subfolder per source, named after its place (`InboxNameFromPlace`). Only the controller puts files there. Workflow and the rules the controller
follows: [controller-guide.md](controller-guide.md); commands: [cli.md](cli.md#sfo-findings-candidates-job).

## Targets only in the permanent storage

Every target (`match`, `sfo findings targets`, and the `misplaced` findings, which use the same rules) is a folder of a
library map or a new folder below one, so it lies in a root scanned with the role `library`. The
findings check it once more and drop any place outside every library root, with a note. Without a
library, no target path exists at all.

## Room at the target

`match` names for each library root how much is free there and what the unit needs (`space`): its
files that no library holds yet. The free space is asked from the file system that holds the root
(a local folder, a mounted share or a network path; on Windows `GetDiskFreeSpaceEx`, elsewhere
`statvfs`). When it cannot be told (root unreachable, a share that does not report it) it is
`unknown`, never an error. `not_enough` adds a note. `sfo findings --summary` does the same per
root for all findings with a target there (`storage` in [cli.md](cli.md#sfo-findings-job)).

## Patterns file

`<database folder>/library-patterns/job-<id>.json`, a target file in the format of
`library propose --out` (`kind: sfo_target_structure`): one target per collection with a naming
habit (`path`, `pattern`, `holds`, `reason`, `examples`). It is written the first time the map is
read and never overwritten: edit a `pattern` by hand and `show` and `match` use it
(`pattern` in the output, new folder names). `--reset-patterns` writes it again from the
rules. A file that does not parse ends the command with `library_patterns_invalid`.

## Settings (`LibraryMatch`)

Starting values, not measured against a real library. The evaluation corpus has a small library
with known truth since version 5, since version 6 the traps of Issue 85 (closed units, an everyday word, a library
that is gone), and since version 7 its second round (a folder of two things, a random name without descriptions,
system clutter, a folder of a person that shares only general features); with the stub, every target there is hit
(measured 14.11.2026 by `EvalCliTests`, `sfo eval --stub`), which checks the wiring, not the model.

| Setting | Default | Reason |
|---|---|---|
| `MinScore` | 0.35 | A period and file type alone (0.40) pass; a file type plus a weak year (0.275) does not: better a new folder than a forced hit. |
| `Margin` | 0.10 | About the weight of the weakest signal; closer than that, two places are equal. |
| `MinContentShare` | 0.10 | One copied photo in ten is a hint where the rest belongs. |
| `FullContentShare` | 0.50 | When half already lies there, the folder is the place. |
| `PeriodToleranceDays` | 2 | Time zones, a late evening, a copy the day after. |
| `MinNameShare` | 0.5 | Half of the source's words in the folder's name. |
| `MinSiblingShare` | 0.5 | The majority of the neighbours are of the same kind. |
| `RoleShare` | 0.6 | A clear majority makes the role; below it the folder is `mixed`. |
| `MaxCandidates` | 3 | Enough to choose, few enough to read. |
| `ModelMaxDepth`, `ModelMaxFolders` | 2, 150 | Purposes are for the upper folders; deeper ones are explained by the rules. |
| `Weight*` | 0.40 / 0.25 / 0.20 / 0.15 | Same content is the hardest evidence, then time, then name; the file type separates little. |
| `WeightContentFit` | 0.40 | A fitting description counts like the same files: it is what tells two occasions of one week apart. |
| `MaxContentCandidates` | 5 | One comparison call with a short list; more candidates than that rarely pass `MinScore`. |
| `FolderSampleSize` | 4 | Enough to see what a folder shows; each described file is a model call the first time. |
| `UnitSampleSize` | 12 | The unit's files are described already; more only lengthens the prompt. |
| `SubfolderWeight*` | 0.35 / 0.30 / 0.15 / 0.10 / 0.10 | For a whole folder the neighbours count most after content: a new occasion goes next to occasions. |
| `RequireContent` | `true` | Time, name and kind of files only say a folder *could* fit; the first real run filled film, episode and cache folders that way (Issue 85). Off: the earlier behaviour, an `uncertain` existing folder. |
| `MinLibraryKindShare` | 0.10 | Below a tenth of its files of the unit's kind, a library is no place for it; a new folder there is no better than a guess. |
| `UnitGapHours` | 3 | Photos within three hours of each other belong together unless both are described as different occasions; a ski morning and a birthday evening are further apart (Issue 85). |
| `MaxUnitParts` | 12 | A split unit is matched part by part; more parts than that are rather a heap of single things, the rest is listed unmatched. |
| `MatchUnclearWorth` | `false` | System clutter and folders of unclear worth get no target (Issue 85). On: they are matched like anything else. |
| `InboxFolder` | `_Inbox` | Below each library root, for files the controller has no home for (Issue 95); the underscore sorts it first and marks it as not part of the order. |
| `Inboxes` | empty | `[ { "Root", "Folder" } ]`: another inbox folder for single libraries, by root path as scanned. |
| `InboxNameFromPlace` | `true` | The subfolder of a source in an inbox is named after its place: the drive label of `sfo places`, plus the folder name of the source root when the source is not the whole drive (`Urlaub-Stick - DCIM`). A root folder name alone is often a general one (Issue 97). Off, or without a known label: the folder name of the source root. |
| `PatternsDirectory` | `library-patterns` next to the database | One file per library job, beside the data it was made from. |

An invalid value ends `show` and `match` with `settings_invalid`, naming every problem.

Command options and output: [cli.md](cli.md#sfo-library-show-job).
