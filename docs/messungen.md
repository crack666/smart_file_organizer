# Measurements

Throughput and judgement quality on the target machine, one section per series, newest first.
How `sfo eval` scores and what each kind means: [evaluation.md](evaluation.md). A number here is
the state on the date it names; measure again before relying on it.

## Three models, and the prompt cache of the directory verdict (18.12.2026)

_Measured 18.12.2026 16:05 to 16:37 local time by the issue sweep on crackdesk (RTX 5090, Ollama on
`localhost:11434`, GPU reserved through the machine's gate), corpus small v9 seed 36 from
`sfo eval generate`, release build of master `b77e289` (app version `1.0.0+b77e2895…`), prompt
fingerprint `cb689fc2ed1e8169`, each model with its own default temperature and context, one database
for the whole series (`run_id` 1 to 7), in this order
(https://github.com/crack666/smart_file_organizer/issues/10,
https://github.com/crack666/smart_file_organizer/issues/124)._

| Run | Model | Parallel | Analysis | Files per minute | Model calls | `directory_verdict` | `file_category` | `sensitive` (false alarms) | `finding` | `target` | `video_kind` |
|---|---|---|---|---|---|---|---|---|---|---|---|
| 1 | gemma4:26b | 1 | 177.6 s | 74.7 | 225 | 72/82 | 92/124 | 208/221 (13) | 17/23 | 11/14 | 22/24 |
| 2 | gemma4:26b | 4 | 155.6 s | 85.2 | 215 | 75/82 | 101/124 | 208/221 (13) | 15/23 | 10/14 | 22/24 |
| 3 | gemma4:26b | 4 | 148.7 s | 89.2 | 217 | 70/82 | 95/124 | 208/221 (13) | 16/23 | 11/14 | 22/24 |
| 4 | qwen3.8:27b | 4 | 284.3 s | 46.6 | 216 | 78/82 | 112/124 | 210/221 (11) | 19/23 | 14/14 | 22/24 |
| 5 | qwen3.8:27b | 4 | 268.3 s | 49.4 | 223 | 79/82 | 112/124 | 212/221 (8) | 18/23 | 13/14 | 24/24 |
| 6 | qwen4-ud:35b-a3b-q4_K_XL | 4 | 318.2 s | 41.7 | 259 | 76/82 | 81/124 | 213/221 (6) | 19/23 | 13/14 | 21/24 |
| 7 | qwen4-ud:35b-a3b-q4_K_XL | 4 | 278.3 s | 47.6 | 255 | 72/82 | 75/124 | 213/221 (6) | 13/23 | 12/14 | 22/24 |

No answer was cut off, every marked file was found in every run (the misses in `sensitive` are false
alarms only). Run 4 and run 6 include loading their model.

Read with care:

- `qwen3.8:27b` judged best in every kind but `sensitive`, in both of its runs: 78 and 79 directory
  verdicts against 70 to 75, 112 categories against 92 to 101, all or all but one targets. It takes
  about 1.8 times as long as `gemma4:26b` (47 to 49 against 85 to 89 files per minute at parallel 4).
  The errors of `gemma4:26b` are mostly photos and videos left as `review_needed` (12 of 29 in run 3),
  those of `qwen3.8:27b` photos taken for screenshots or left open (10 of 12 in run 5).
- `qwen4-ud:35b-a3b-q4_K_XL` (MoE, 25 GB loaded, all on the GPU) has the fewest false alarms (6), but
  leaves most photos open: 35 of 49 category errors in run 7 are `photo` → `review_needed`. Its
  answers are the longest (about 210 to 220 answer tokens per directory verdict against 125 to 150).
- From this series the default model is `qwen3.8:27b` since 18.12.2026 (`appsettings.json`,
  `OllamaOptions`), because wrong judgements cost more than time
  ([evaluation.md](evaluation.md)). A `settings.json` that names a model keeps it.
- Two runs per model separate `qwen3.8:27b` from the others; they do not separate `gemma4:26b` from
  `qwen4-ud` in the directory verdict.

**Prompt cache of the directory verdict** (`pre_assessment` in `model_calls`, re-measured for
https://github.com/crack666/smart_file_organizer/issues/124 after the prompt changes since 13.11.2026):

| Run | Model | Calls | Prompt tokens | From the cache | Answer tokens per call |
|---|---|---|---|---|---|
| 1 | gemma4:26b, parallel 1 | 32 | 19,420 | 2,862 (14.7 %) | 126 |
| 4 and 5 | qwen3.8:27b, parallel 4 | 33 | 18,472 | 924 (5.0 %) each | 150 and 153 |
| 6 | qwen4-ud:35b-a3b-q4_K_XL, parallel 4 | 33 | 18,901 | 5,204 (27.5 %) | 222 |

On 13.11.2026 (gemma4:26b, one slot) the share was 2 % with about 160 answer tokens. The runs 2 and 3
of `gemma4:26b` took 87 % and 95 % from the cache, because run 1 had just sent the same prompts on the
same corpus; that is the repeat of a corpus, not what a new folder tree gets. Within one run the
directory prompts share little beyond the system part, so the cache does not carry this phase.

## Parallelism 1, 2, 4, 8 with gemma4:26b (22.11.2026)

_Measured 22.11.2026 16:34 to 16:47 local time by the issue sweep on crackdesk (RTX 5090, Ollama on
`localhost:11434`, GPU reserved through the machine's gate), corpus small v9 seed 36 from
`sfo eval generate`, release build of the branch of
https://github.com/crack666/smart_file_organizer/pull/115 (reports app version `1.0.0+b8f8223`),
prompt fingerprint `cb689fc2ed1e8169`, one run per setting, one database for the whole series
(`run_id` 1 to 4), `--parallel` sets `ollama.max_parallel_requests`
(https://github.com/crack666/smart_file_organizer/issues/10)._

| Parallel | Analysis | Files per minute | Model calls | `directory_verdict` | `file_category` | `sensitive` (false alarms) | `finding` (superfluous) | `target` | `video_kind` |
|---|---|---|---|---|---|---|---|---|---|
| 1 | 185.4 s | 71.5 | 225 | 74/82 | 101/124 | 209/221 (12) | 19/25 (5) | 10/14 | 22/24 |
| 2 | 138.3 s | 95.9 | 219 | 70/82 | 95/124 | 211/221 (10) | 19/25 (6) | 12/14 | 22/24 |
| 4 | 147.4 s | 90.0 | 234 | 74/82 | 104/124 | 209/221 (12) | 21/25 (6) | 11/14 | 22/24 |
| 8 | 146.3 s | 90.6 | 229 | 74/82 | 103/124 | 208/221 (13) | 19/25 (5) | 11/14 | 22/24 |

Files per minute counts the 221 files the `sensitive` kind scores, over the analysis time; the scan
took under a second in every run. No answer was cut off. Every marked file was found in every run
(20 of 20); the misses in `sensitive` are false alarms only.

Read with care:

- The model was not loaded when the run with parallel 1 started, so its time includes the first
  load, and its gap to the others is smaller than the table shows.
- From 2 requests on the time no longer falls: 2, 4 and 8 lie within 10 s of each other, one run
  each. The default of 4 (`appsettings.json`) is 9 s slower than 2 here, within what one run can tell.
- The judgements differ between runs by a few hits in either direction without a trend over the
  parallelism; one run per setting cannot separate that from chance.
- The comparison with other models is the section above (18.12.2026). Since 09.12.2026 the agent
  chooses the models (decision of the owner at https://github.com/crack666/smart_file_organizer/issues/10).
  (Until 18.12.2026 night this line said: "which models go into it is the owner's call"; until the
  afternoon of 18.12.2026: "A comparison with other models has not been run yet.")
