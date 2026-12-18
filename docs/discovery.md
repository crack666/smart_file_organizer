# Discovery: a metadata preselection before the scan

Issue: https://github.com/crack666/smart_file_organizer/issues/130

`sfo discover` says which folders of a large target (a whole drive, a profile) are worth a full `sfo scan`. It
reads a metadata inventory that the Speicherfresser command line made: names, sizes, counts and times, never file
content. It opens no file of the target, writes no database, calls no model and changes nothing. The full scan, the
scan rules, the content checks and the judgement stay where they are; the default scanner and its Linux path are
unchanged.

```bash
speicherfresser folders D: --top 300000 --json -q > folders.json
speicherfresser files   D: --top 2000000 --json -q > files.json
sfo discover folders.json --files files.json --top 300000 --slots 20
sfo scan "<a proposed folder>"
```

The reports hold every name of the target: they belong neither into a repository nor into a chat.

## Rules

In this order, each with its reason in the output:

1. **Technical.** A folder named like a cache, build or dependency (`node_modules`, `.git`, `__pycache__`, `.venv`,
   `Cache`, `obj`, `target`, `temp`, `site-packages`, ...) goes to the list `technical`, the topmost one only. That
   list is the business of the technical clean-up (`speicherfresser-audit` in the Speicherfresser repository), not
   of a scan. Documents and photos below such folders are counted in a gap line, so they are not lost silently.
2. **Personal.** A folder with documents or photos of its own is ranked by how many (documents weigh three
   times), never by bytes. This lane keeps half of the slots (`--slots`, default 20), so four small PDFs beside
   12 GiB of disk images still get their place.
3. **Bulk.** A folder with at least 64 MiB of archives, disk images or videos of its own. The reason says
   "content not checked": a large archive may hold the only copy of something.
4. **Size.** The remaining slots go by bytes, leaves first, counted without the technical folders and the folders
   already proposed below it, so the parent of a cache does not come back in through the bytes of the cache.

A proposed folder below another proposed folder is merged into it (`covers`): the scan of the upper one reaches
it. The same inventory gives the same proposal.

`gaps` names what the inventory cannot say: unreadable folders ("not judged", never empty), entries the scanner
skipped, a list that may be cut by `--top`, a missing file list (then only names and bytes decide), an inventory
older than 24 h, and the limits of the scanner way `dir` (bytes estimated, hard links per name, junctions not
reported). Hard-linked files are named in the reasons of their folder.

## Contract gaps

What the reports of Speicherfresser (`folders --json`, `files --json`, read 18.12.2026 at speicherfresser
`d854b2e`) give and what a preselection for this program would need:

| Need | Today | Gap |
|---|---|---|
| Paths | full paths, UTF-8 JSON | none |
| Size against occupied | `size` and `allocated` per folder and file | `dir` estimates `allocated`; fine for ranking |
| File kinds per folder | only through the file list | **gap**: no per-folder counts by kind; the file list is the only way |
| File list | `files --top N`, sorted by occupied bytes | **gap**: small files fall off first. On D: with `--top 100000` the smallest listed file had 416 KiB, so not one ordinary document was in it |
| Times | `modified` per folder and file | no oldest/newest file time per folder; data age only from the folder time |
| Origin (download, camera, copy) | none | **gap**; Zone.Identifier is not kept in snapshots on purpose |
| Unreadable areas | `scan.unreadable` (up to 200 by name), `skippedEntries` | beyond 200 only a count |
| Reparse points, junctions | not reported; `dir` does not follow them | **gap**: a junction is invisible, its target is counted where it lies |
| Hard links | `links` per file; `allocated` counted once in folder sums | none for ranking |
| Age of the inventory | `scan.takenUtc` for snapshots and the task | none |
| Scale | full file list of D: (1.8 million files) is 465 MB JSON | **gap**: reading it whole costs 2.8 GB of memory (below) |

The one change in Speicherfresser that would close the three large gaps at once is a folder report with counts by
kind of its own files (documents, photos, archives/images/video, other) and the oldest/newest file time. Then
`folders --json` alone (56 MB for D:) would carry the personal lane, and the file list would not be needed.

## Measurements

**Fixture**, 18.12.2026 03:20, crackdesk, `DiscoverCommandTests.FixtureMeasurement_KeepsTheRelevantAreas`
(Speicherfresser CLI from the branch `b5-shell`, way `dir`): a generated folder with a tax folder (5 PDFs, 20 KiB),
three disk images (144 MiB), a cache (1,500 files), a dependency folder (800 files), 150 photos, a download folder
with a PDF, a 70 MiB archive, a hard link and a junction, and an unreadable folder; 2,461 files in all.

| Step | Time | Files |
|---|---|---|
| Inventory (`folders` + `files`) | 0.25–0.31 s | 2,461 seen |
| `sfo discover --slots 6` | 0.02–0.03 s | 4 folders proposed, 161 files |
| `sfo scan` of the whole fixture | 0.48–1.13 s | 161 |
| `sfo scan` of the 4 proposed folders | 0.26–0.28 s | 161 |

Tax folder, photos and downloads were proposed (personal), the images as bulk; cache and dependencies went to the
technical list, the unreadable folder into the gaps. The 161 files are the same on both ways: the scan rules of
this program already skip caches and dependencies, so on a small tree the preselection saves nothing. Before the
fix in this package the size lane proposed the parents of cache and dependency folder; scanned as roots they
brought in 1,500 files more (1,661).

**Real drive**, 18.12.2026 03:25, crackdesk `D:` (NTFS, 1.81 million files, 198,000 folders), Speicherfresser
installed task (way `task`, no admin, no UAC), only counts recorded here:

| Step | Time | Size |
|---|---|---|
| `folders D: --top 300000 --json` | 2.8 s | 56 MB |
| `files D: --top 2000000 --json` | 5.5 s | 465 MB |
| `sfo discover --slots 20` (debug build) | 7.6 s, peak 2.8 GB | 19 folders: 14 personal, 5 bulk |

The 19 folders hold 107,000 of 1.81 million files (5.9 %) and 838 of 2,160 GiB; 2,653 technical folders (62 GiB)
were set aside, with 17,551 documents or photos below them named as a gap. A full `sfo scan` of `D:` was not run
for comparison: it would read and hash all 1.8 million files.

## Decision

Decided by the agent on 18.12.2026 (see the issue):

- **Adapter over the report contract, no shared library now.** `sfo discover` reads the JSON reports and
  references no code of Speicherfresser. Speicherfresser is Windows-only (MFT, task); this program runs on Linux
  too, and its scanner, scan rules, link and error states and the guard for marked files stay as they are. A
  neutral common core would only pay once both sides need the same data model, and the reports are enough for
  that today.
- **Speicherfresser should report kinds per folder** (contract gaps above) before discovery goes further; the
  full file list does not scale (465 MB, 2.8 GB of memory) and drops small files when it is cut. Until then
  `sfo discover` stays a command for a person or a controlling model, not a step of `sfo scan`.
- **Linux and network drives** keep the ordinary scanner; discovery is optional and only where a report exists.
- Nothing here releases anything for deletion or uninstalling; size is a measurement, dispensability is a
  separate claim, and the technical list is a hint for the clean-up audit, not a verdict.
