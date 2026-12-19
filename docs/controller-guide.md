# Deciding targets as the controller

Where the files of a finding go is decided by a controlling model (or a person) outside sfo, not by the local model
(https://github.com/crack666/smart_file_organizer/issues/95). sfo gives the facts as JSON and records the decision;
it never calls the controller. This page is the workflow and the rules the controller follows. The commands are in
[cli.md](cli.md#sfo-findings-candidates-job), the codes in [glossary.md](glossary.md#who-decided-a-target-targetdecidedby).

The whole way around this step, from the first scan to the plan in front of the person, is in
[agent-guide.md](agent-guide.md).

## Why

The local model judged target folders badly in the first real runs: it took general features that half a library
shares (indoor, a person, winter) for a fit, and named new folders after a file name. A rule cannot repair that
judgement, and a bigger model belongs in the controller, which reads the facts and can look closer where it is unsure.
The local model stays available for describing single files and folders, and as `sfo findings targets --local-model`.

## Workflow

All commands with `--json`. `<job>` is the source job, `<lib>` a library job.

1. **Prepare.** `sfo scan`, `sfo analyze` (descriptions of the files), `sfo compare <job> --against <lib>`,
   `sfo bundles build <job>`. Optional: `sfo findings targets <job>`; by default the rules only, which stores the
   certain cases (the same files already in a folder) and leaves the rest without a target (`no_model` and the like).
2. **Get the facts.** `sfo findings candidates <job>`. In the head, per library: free space, inbox and the top level
   (`top_level`: each folder below the root with counts, kinds of files and period), so you see how the library is
   ordered before looking at a single finding. For each finding: kind, size, period, kinds of files, what its
   files show (`described`), the parts of a mixture, and per part the candidate folders of the rules with their score,
   reasons, counts, period, a few file names and the stored description (`described` false when none). Candidates
   that fit by period and kind of files only, in a broad folder, are listed apart as `weak_candidates`: they are
   rarely the place for loose files. Large jobs: page with `--offset` (`next_offset`), or narrow with `--key`,
   `--limit`, `--names`, `--max-kb`. A finding that alone is over `--max-kb` comes cut (`candidates_kept` per part);
   ask for it with `--key` and a larger cap before deciding it. Since 14.11.2026 (Issue 103) the head also carries
   `hints`, what a person wrote about the library in its hints file
   ([where it lies](cli.md#sfo-findings-candidates-job)), and videos carry `origin`: the kind (film, episode, own
   recording, screen recording, web clip, music video), the recording device and the titles of films and series.
   Since 23.11.2026 `origin` also counts images per origin (`camera`, `screenshot`, `scan`, `download`, `received`)
   and audio files per kind (`speech`, `music`, `audiobook`, `podcast`, `sound_effect`).
3. **Look closer where needed.** `sfo library folder <lib> "<relative path>"` lists a folder's subfolders and files.
   `sfo library describe <lib> "<relative path>"` lets the local model describe that one folder from a few of its
   files and stores the description; it is the only step that calls a model. Describe only folders you are about to
   decide on.
4. **Decide.** Per finding (or per part of a mixed one, `part`): an existing folder, a new folder (also in
   folders that are new), the inbox of a library, or no target, each with a reason.
5. **Record.** One at a time with `sfo findings place <job> <key> --status ... --reason ...`, or all at once with
   `--file decisions.json` ([format](cli.md#sfo-findings-place-job-key)). A refused decision (`placement_refused`)
   refuses the whole file; fix the named problems and record again. `--withdraw` takes a decision back.
6. **Plan.** `sfo findings accept <job> <key>...`, then `sfo plan create <job>`. The plan moves files to the recorded
   places; `no_target` stays where it is. What the library holds already and what is disposable comes in only with
   `sfo plan add <plan> --backed-up --disposable`, as proposals. A recorded decision stays through later `sfo findings targets` runs.

## Rules for the decision

The local model failed at these; the controller should not.

- **Kind and device first, then the structure of the library, then decide.** For videos read `origin` before
  anything else: a film, an episode of a series and an own recording of a phone or action camera belong to different
  places even when period and size agree. Then read how the library orders that kind (`top_level[].origin`, the
  `hints` of a person, the folders of a candidate with their `origin`), and only then decide. A series episode goes to
  the series and season it names, a film to a folder of its own title and year in the style of its siblings. A kind
  that is `certain` comes from metadata, name or companion files; a `likely` one from the model; `disputed` counts
  videos where the model said otherwise, so look at them. A mixed finding is split by kind first. The same holds for
  pictures and sound: camera pictures go with the photos of their time, a `download` or a `received` picture rarely
  does, and an audiobook goes to the audiobooks of the library, not to the music.
- **The hints of a person come before your reading of the structure.** They are what the owner wants; where the
  folders say something else, follow the hints and say so in the reason.

- **General features are no reason.** "Both show people", "both are indoors", "both are photos from winter" fit half
  a library. A fit needs a concrete shared thing: the same occasion, the same place, the same named people, the same
  issuer or contract, the same files already there, or names and period that agree with the folder's own.
- **A file name is no folder name.** `IMG_0815`, `scan_003` or `Document (2)` name no occasion. A new folder is named
  after what the files show (occasion, place, topic) in the style of its siblings (`new_folder.pattern`, the names in
  `subfolders`); when nothing names it, use the inbox.
- **The period alone is weak.** A folder that covers the same days but shows something else is not the place; check
  `described` against the folder's description, or describe the folder. A `weak_candidates` entry (a broad folder
  of the right years) is no reason by itself; take it only when `top_level` and what the files show agree.
- **Kept whole stays whole.** A finding with `keep_whole` true is a named folder or device copy: it goes as a whole
  under its own name, so the target is the folder it goes into. With `keep_whole` false the files lie directly in the
  target. `destination_relative` in the answer says where they end up.
- **Parts are decided apart.** A `split` finding mixes things; decide each part, and leave a part you cannot place
  without a target rather than forcing it next to the others.
- **When in doubt: inbox or no target.** A wrong target buries files in a folder nobody looks into for them. The
  inbox (`_Inbox/<inbox_name>` below the library root by default; `inbox_name`, named after the drive label of the
  source, is in the head of `findings candidates`) keeps them findable; `no_target` leaves them where they
  are. Both are decisions with a reason, not failures.
- **A marker points at something important.** Since 14.11.2026 (Issue 99, setting `Sensitive:Disclosure`, default
  `open`) a marked file or folder shows its names, subfolders and description like any other, with `sensitive` and
  `markers` as the hint: here lies something that matters (a tax return, a doctor's letter, logins). Use it to keep
  such things together and findable, never to put them in a folder nobody looks into. A file with access data
  (`credentials`, `keys`) shows name, markers and its short classification, never its text; do not try to recover
  it. Marked files of the source stay in their own `sensitive` findings, decided by a person one by one. Before that
  date (now `restricted`) marked files showed path and markers only, and a folder holding one showed no names,
  subfolders or description: a marked file in a library root hid its whole `top_level` (`top_level_withheld`).

## What sfo checks when a decision is recorded

The target lies below a root of the libraries of the comparison and is not the root itself; it lies in no protected
place (user profile, system drive, `Plan:ProtectedPlaces`); each level is a valid folder name; an existing folder is
one of the library scan; a new folder does not exist yet; a part exists. The problem codes are
listed in [glossary.md](glossary.md#why-a-decision-was-refused-placementproblem). Nothing on disk changes until a
plan is approved and applied.
