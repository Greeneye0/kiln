# pipe: the engine of Kiln's build and checks

`pipe` runs a graph of steps on the machine it is started on. A step has declared inputs, a command, outputs and needs.
Python 3.12, standard library only, Linux, git. No service, no database. This page is the contract that every script,
catalogue file and later part of the pipeline builds on. Tests hold it: `pipe run pipe-tests`, or in `tools/pipe`:
`python3 -m unittest tests.test_graph` (one file; without a file name: all). `pipe run pipe-kills` kills every publish step at every call to the outside, at 20 moments at least.

```
pipe plan   TARGET              what would run and why, forecast, everything missing; builds and changes nothing
pipe run    TARGET [--here] [--fresh] [--again-checks] [--keep-going] [--only STEP]     the same command again resumes
pipe get    TARGET[@COMMIT] --to DIR    what a target makes, as files in DIR: out of the store, or made here first
pipe check  [ID…] [--full|--release|--tier T] [--base COMMIT] [--plan]     without an ID: what your changes touch
pipe fix    ID… [--patch FILE]  makes the generated files a check compares, in the working tree
pipe status [RUN] [--json]      the answer in the first line; red steps, what runs, what waits. --checks: only the line of every check
pipe why    STEP [RUN]          key, inputs, and which input changed since the last result
pipe log    STEP [RUN]
pipe accept STEP --reason "…"   a person decides an UNSURE step of the last run
pipe lab    check | run | try | ask | judge | list | ready | game | world | part | drive | words        server labs: labs/README.md

pipe plan   release:VERSION     is the release's data in order? What would run
pipe run    release:VERSION --input release=DIR --input image=DIR --input symbols=DIR     checks, receipt, everything before "go"
pipe go     VERSION --receipt ID      publish it; the same command again goes on
pipe undo   VERSION             take it back: the channel manifests first
pipe hold   VERSION --reason "…" | --lift
pipe status VERSION [--json]    how far a release is, what is open
pipe prove  VERSION | RECEIPT.json [--input NAME=DIR]

pipe work   TARGET --post DIR   take steps of a run whose engine is on another machine      (these three are started by the door,
pipe unit   --post DIR --unit NAME -- run TARGET … | check …   a run that outlives this connection     see "Several machines")
pipe talk   DIR                 between a post box and the door
```
A TARGET is a `[target.x]`, a step, or an entry with `discover` (all its steps). For all that start steps: `--input NAME=DIR` gives a folder outside
the repository, `--cores N` and `--ram-gb N` limit the engine, `--has TAG` says what this machine offers. Without them the engine takes the
share of the job it runs in: `PIPE_CORES`, else `CMAKE_BUILD_PARALLEL_LEVEL`, and never more than its control group allows; else the whole
machine. `--anew STEP` takes that step's result from no store. `--ahead` leaves only what is built without version, commit and date: what can be
made before the release's commit exists. `run --cold --post DIR` is the proof from nothing (`--same-bytes`: to the last byte), `plan --machines N --json` the forecast for 1 to N
machines. Releases have their own part below: "A release".

`pipe get` brings the outputs of the steps that a target names (its checks are not run). Without `@COMMIT` it means the working tree as it is, with
its changes; with it that commit, whatever is checked out. What stands on an effect is made anew each time, as an effect is in no store. Several callers of the same thing wait for one build and then each get their
own copy: ordinary files, 644 or 755, that they may change. In DIR it takes away what an earlier `get` put there (`.pipe-get.json` is the
list), leaves everything else, and refuses (exit 4, nothing changed) when a file that is not from it is in the way. If the build is not green, its
exit code comes back and DIR stays as it was. With `--post DIR` it also takes from the shared store. A commit that is built in another image than this pipe's is refused, and
so is `PIPE_SEAL=none`; with `--unsealed` that goes, with a loud line and `"unsealed": true` in `.pipe-get.json`.

`pipe check` compares the working tree, new files included, with the commit where the branch left `origin/main` (else `main`, or
`--base`). It works out the steps of both and compares them one by one. A check is touched when a file it reads differs, is new or went,
when its entry differs, when the build image changed under something that is built for it, or when something it depends on is touched. If this
pipe cannot read the step files of then, every check counts as new. The tiers hold each other: `edit` < `merge` < `full` < `touched` < `nightly`;
`release` stands alone and needs `--input release=DIR`. The tier `touched` is for checks that are too long for every full check: `pipe check` runs
those that the change touches, `--full` says that it left them out. `--plan` lists every check there is, by what happens to it;
`--plan --json` is that plan as `pipe plan --json` gives it, with `notes` (what is not checked) and `base` (the commits it compared with).
`--base` can be given twice: when main was merged in crosswise, a branch left it at two commits.

What was not checked is always said, after the verdict: touched checks of the nightly tier and of a finished release, those whose input folder
was not given, checks that are gone, changed files that no check reads, and with `--tier` the tiers above it. A nightly check whose input folder
was not given is left out of `--tier nightly` and named (`NOT CHECKED`); any other tier is refused without it, since a release asks for them whole. **A run of nothing is no pass:**
if a change touches no check of the full check, the command says NOTHING CHECKED and ends with 2, with `--plan` too.

`pipe fix ID` runs the check's `fix` command as a build step, so it sees what the check sees and never the working tree, and then copies
the files it made to their places; files that match `fixes` and are no longer made are removed. Every file is looked at before the first is
written: if one was changed while pipe worked, or lies behind a link, nothing is written. A file with changes that are not committed is
named, and what it held goes to `before/` in the run's folder. `--patch FILE` writes a patch
for `git apply` instead, for a run on another machine. It is the one build step that does not run in the build image: so it works in any
checkout, with the tools that the check itself needs.

Folders: store `~/kiln-store` (`PIPE_STORE`), runs `~/kiln-runs` (`PIPE_RUNS`). Machine name and class in results:
`PIPE_MACHINE` (else the host name), `PIPE_CLASS` (else cores and memory, `16c64g`).

## A step, start to end

In `pipeline/steps.toml` (or a check in `pipeline/checks/<area>.toml`, as `[check.count-lines]` without `kind`):
```toml
[step.make-list]
run  = "pipeline/run/make-list.sh docs"
src  = ["docs/**/*.md", "!docs/drafts/**"]       # everything it reads; the script itself always counts
kind = "build"
out  = ["list.txt"]
why  = "the list of all pages"

[step.count-lines]
run  = "pipeline/run/count-lines.sh"
deps = ["make-list"]
kind = "check"
why  = "the list of pages is not empty"
```
`pipeline/run/make-list.sh`, executable (`git update-index --chmod=+x`), and `pipeline/run/count-lines.sh`:
```bash
#!/usr/bin/env bash
set -euo pipefail
find "$1" -name '*.md' | sort > "$PIPE_OUT/list.txt"       # it starts in $PIPE_SRC
```
```bash
#!/usr/bin/env bash
set -euo pipefail
n=$(wc -l < "$PIPE_DEP/make-list/list.txt")
echo "{\"tests\": {\"run\": $n, \"skipped\": 0}}" > "$PIPE_REPORT"       # 0 of them: UNSURE, not green
```
`pipe plan count-lines`, then `pipe run count-lines`. If it is red: `pipe log count-lines`.

## Formats

Every file carries its format number: `schema = 1` in TOML, `"schema": 1` in JSON, one line `1` in the store's `format`.
A file with another number is refused, never guessed. The numbers are in `formats.py`.

### A step: `pipeline/steps.toml` (`[step.NAME]`) and `pipeline/checks/*.toml` (`[check.NAME]`)

Both tables take the same fields. An unknown field, table or option ends the command (exit 4). `like = "OTHER"` takes over every field of another
entry of the same table and file that this one does not name itself: for a step that differs only in what it takes in (`rust-windows-signed`).

| Field | Meaning | If left out |
|---|---|---|
| `run` | script in the repository (executable file) and its arguments; `{name} {path} {dir} {shard}` with `discover` | must be there |
| `why` | one line: what it makes or proves. For a check it is the text of its PASS/FAIL line. `{NAME:x-*.zip}` = what the one `*` stands for in the one file of that input folder (a release's version, for example) | must be there |
| `kind` | `build` `pack` `check` `lab` `effect` `fetch` | `check` in a `[check]` table, else must be there |
| `src` | patterns of the files it reads. `*` stays inside a folder, `**` crosses folders, `!x` takes files out, `NAME:x` is a file of the input folder NAME. `SUBMODULE.commit` is a file with the commit a submodule is pinned to. A pattern without a file is an error, also when `!` took its last one | `[]` |
| `deps` | steps whose outputs it reads (an entry with `discover` = all its steps). `STEP:bin/{name}/**` takes only the outputs that match: only they are laid out and count in the key; a pattern without a file is `BROKEN`. `stage:NAME`: a stage whose files it reads, see "A build that still runs" | `[]` |
| `out` | patterns of the outputs it leaves in `$PIPE_OUT`. Others are refused, a pattern without a file is refused | `[]` |
| `discover` | patterns; one step `ENTRY/NAME` per file found; finding none is an error; in an input folder, a pattern without a file is a step `ENTRY` that is `BROKEN`, also beside others that find some. The file counts as read, also when a `!` pattern in `src` leaves out the others of its kind | |
| `name` | `stem` (file name without its ending) or `path` (all of it, `/` allowed) | `stem` |
| `reads` | more patterns, or the name of a file beside the hit that holds `schema = 1` and `reads = […]`, and `deps = […]` if the hit needs more than the entry names | |
| `split`, `shards` | `class` `file` or `spec` with `shards = 4`: four steps `ENTRY/NAME@1of4`… that run side by side, see "Shards". `project` and `none`: one step, `{shard}` is `all` | `none` |
| `needs` | what the machine must offer: a program on PATH or a tag given with `--has`. `pc` only for `effect`. Name compilers and the like here if the step is not sealed: its key knows a program outside the system's packages only by this | `[]` |
| `env` | names of environment values it may see; they are in the key | `[]` |
| `private` | names of environment values it may see that no key, plan or journal shows; without them it is `INFRA`. Only for `check`, `lab`, `effect`: they always run | `[]` |
| `stamp` | `true`: it sees version, commit and date. Only steps that `[settings] stamped` names | `false` |
| `net`, `sha256` | `net = true` only for `fetch`, and each fetch names the SHA-256 of what it brings | `false` |
| `verify` | reads the outside world back; every `effect` has one | |
| `cache` | names of folders that stay on this machine from run to run, writable; not in the key | `[]` |
| `cores` | the most it can use: a hint. What is held back for it is less where its last passes used less, see "What is held back" | 1 |
| `ram_gb` | the step ends if it uses more. See What is held back for reservations | 2 |
| `limit_s` | hard limit. Time in which the step stood still (a frozen scope, a machine asleep) does not count | 600; build, pack, fetch 3600 |
| `est_s` | until results are known | 10 |
| `tier` `class` `owner` `protects` | `edit merge full touched release nightly`; `pure timing network device release`; free text. Every entry of `pipeline/checks` has all four. A `timing` step measures time: it runs with nothing beside it, here or on a helper, once nothing else can start there | |
| `fix`, `fixes` | the command that makes the generated files this check compares, and their patterns (repository paths) | |
| `covers` | files that look like a test, or tools with `--check`, that this entry runs besides what it discovers and names | `[]` |
| `only` | the kinds of release that have this step, out of `stable` (1.0.0), `dev` (0.2.0-dev.34) and `beta` (a test build, 1.0.0-beta.2). For any other it is as if nobody had written it: targets, stages, their `files` and `deps` go without it. The kind is that of the version of the newest data file, before there is one that of `VERSION` | every kind |

Other tables of `steps.toml`: `[settings]` with `unnamed_paths = "fail"|"off"` (a repository path that no step names makes
`plan` fail), `stamped = [patterns of step names]` and `shared_caches = [names]`: caches that travel to other machines, only for those whose
files are written once under a name that says what is in them (ccache, sccache). `unsealed_caches = [names]` travel from steps outside the build image too,
where every machine has other programs: only for a cache whose names hold the compiler and all it read, as those of `cc.py` do. In a release's lane
(`PIPE_TRUST`) only what that lane made; `[unused]` with `"pattern" = "why no step needs it"`;
`[input.NAME] why = "…"`, a folder given with `--input`; `[stage.NAME] why = "…"`, a stage of the build that makes such folders; `[target.NAME] why = "…"`, `steps = […]`
(a target may also stand in `pipeline/checks/*.toml`, beside its steps; a target named in `steps` stands for its steps). `[stage.NAME]` may also name
`steps` and `files`, see "A run that makes the folder itself".

### What a step sees

It starts in `$PIPE_SRC` with a clean environment: `PATH`, `LANG=C.UTF-8`, `TZ=UTC`, an empty `HOME` and `TMPDIR`, the names in
`env`, and what follows. Inputs are read only (files 444 or 555): a step that writes into one all the same is `BROKEN`, and the run ends, since
other steps read the same file. (`chmod u+w` alone is no write: a machine that clears away the folder of an ended run does that
to files which are links to the store's.) The files of an input folder are copies, so the folder itself is out of its reach. Checks of one run that declare
the same files work in one folder (`views/N`; one that none shares has its own): a file that one of them puts there, or takes away, is found like a changed one.

| | |
|---|---|
| `PIPE_SRC` | exactly its declared files (sealed: `/k/src`), read only |
| `PIPE_DEP` | `$PIPE_DEP/<step>/…`, the outputs of each dependency (`/k/dep`), read only |
| `PIPE_IN` | `$PIPE_IN/<NAME>/…`, its declared files of an input folder (`/k/in`), read only |
| `PIPE_OUT` | empty, for its outputs (`/k/out`): files, and links that stay inside it. `PIPE_OUT_PATTERNS`: the patterns of its `out`, one on a line |
| `PIPE_CACHE` | `$PIPE_CACHE/<name>/` (`/k/cache`) |
| `PIPE_PARTS` | only for `kind = "lab"`: the store's `part/` under its own path (a lab step is not sealed), writable: the game, Wine and Kiln that `pipe lab` puts a server together from. They are not in the key, since a lab always runs; its result names each with its hash (`parts`) |
| `KILN_LAB_GAME` | only for `kind = "lab"`, when it is set where `pipe` was started: a folder of this machine with the game's server (`pipe unit` hands it on). Not in the key either |
| `PIPE_REPORT` | a file it may write, see below |
| `PIPE_CORES` `PIPE_RAM_GB` | its share. `CMAKE_BUILD_PARALLEL_LEVEL` and `CARGO_BUILD_JOBS` are set from it. `PIPE_ALL_CORES`: what all steps of the run have together on this machine, not in a sealed step |
| `PIPE_MARK` | different for every try; everything the step starts can be found by it. Not in a sealed step: its container has the label `kiln.run` |
| `PIPE_SUBMODULES` | only with a submodule in `src`: `{"third/x": {"commit": "…", "date": 1766600000, "inside": {"path/below": "<commit>"}}}` |
| `PIPE_STEP` | its name; with `stamp`: `PIPE_VERSION`, `PIPE_COMMIT`, `PIPE_DATE` (seconds since 1970) |

Exit 0 is PASS, everything else FAIL. A step that knows better writes `$PIPE_REPORT`, a JSON object with any of `verdict`,
`message`, `tests`, `findings`, `facts`, `controls`, `parts`, `health`, `evidence`. A report can make an exit 0 worse and can turn a
nonzero exit into `UNSURE`, `INFRA` or `BROKEN`, never into `PASS`. `tests.run` counts what really ran, without the skipped ones: 0 makes an
exit 0 `UNSURE`, since a check that ran nothing proves nothing. If that is in order (a suite that skips itself where it cannot run), the report says
`"verdict": "PASS"` itself; then the step is green and `status` names it. A check that is green and did not check all it could here gives a
`message` that begins with `left out: `; `status` names it too. Nothing is ever read out of a log.
When a step ends, everything it started is ended too (a sealed step that exits 0 and leaves something at work is `BROKEN`): also what called `setsid` or lost its parent. Each step runs in a systemd scope of its own
where systemd gives one (`PIPE_SCOPES=none` switches that off; `PIPE_SCOPE_NAME` is the beginning of the scopes' names; the steps of the entries in `PIPE_FIRST`
get their processor time before everything else on the machine, for a server that must not run slow), else below a watcher
that orphans fall back to. In a scope that holds for everything; without one, a process that clears its environment is found as long as the
engine or one of the step's two watcher processes lives.

### What is held back

The engine and each helper reserve 1.5 times the greatest memory peak of the last five passes, at least 0.5 GB and at most
the step's limit. Steps without history, retries, timing steps, labs and effects reserve their full limit. Keep enough extra
room for any one step to grow to its limit. Count the greatest difference between a limit and a reservation, including the
new step. Five 6 GB steps at 0.5 GB each need 8 GB together. The other 19 GB of a 27 GB share can go to a new job that
reserves its full 19 GB.

Before starting a step, wait while less than 10% of a cgroup limit is free, discounting reclaimable file cache.
Without a group limit use the machine's available memory. Running steps continue. Several simultaneous spikes can still
exhaust a share. The step gets a higher `oom_score_adj` than its watchers (in a
container the image's first program sets it; `docker run --oom-score-adj` would forbid that program its own 0). When the machine or the whole job runs out of
memory, a retry reserves the full unchanged step limit. Only a breach of the step's own limit raises it by half for one retry.
A second breach is a failure.

For cores, the engine takes the greatest `cpu_s / wall_s` of the last five passes and rounds up to the next half core, with a minimum
of 0.5 and a maximum of `cores`. It uses results of this machine's class where available, otherwise any class, and includes the
door's measurements (`usage`). The step still gets the requested `PIPE_CORES` up to the machine's share. Unknown steps, retries,
timing steps, labs and effects keep their usual core reservations. The forecast uses the same rules. The journal's `start` line
records the limits in `cores` and `ram_gb` and the reservations in `held`.

### Shards

`split = "class"` with `shards = 4` makes of each project the steps `ENTRY/NAME@1of4` to `@4of4`, and `ENTRY/NAME`, which starts nothing:
the engine adds the shards up there. Every shard's script finds out all units (classes, files, specs) of the project and runs its
own: `tools/pipe/shards.py {shard} "$PIPE_DEP/.times.json" <units` prints them (Python: `shards.pick`; both need `formats.py` beside it).
`.times.json` holds the last known seconds of each unit, from the last green `ENTRY/NAME` in the store of the machine with the engine; the times are in
the shard's key, and go along when a helper takes the shard. A step with `class = "timing"` goes to a helper that has nothing else to do, and is alone there. It never goes to one that was
started with `--no-timing`, because its machine has other work too.
A helper gets what has no room on the run's own machine; only a `lab` goes to one first, away from the compilers.
A shard reports `"tests":{"run":9,"skipped":0,"units":{"A":[3,1.2]},"whole":{"A":3,"B":6}}`: what it ran (cases, seconds) and all cases there are.
`ENTRY/NAME` is `BROKEN` when a unit ran in no shard or in two, ran fewer cases than there are, or when two shards see another whole.

### The key

SHA-256 of this canonical JSON (sorted keys, no spaces, UTF-8), which is itself kept in the store under that hash:
```json
{"schema":1,"step":"…","run":["…"],"script":["pipeline/run/x.sh","100755","<git blob id>"],"out":["…"],
 "src":[["path","mode","<git blob id>"]],"inputs":{"release":[["path","mode","<sha256>"]]},"deps":{"native":"<output digest>"},
 "image":"<digest>","env":{"NAME":"value or null"},"sha256":null,"stamp":null}
```
A dependency counts with the digest of its **output**, or of the part the step takes. `cores`, `ram_gb`, `limit_s`, `cache`, `why` and the like are not in it.
So the same bytes have to come out of any number of cores and of an empty cache (`pipeline/image/README.md`, "In a step"). How the engine and the
seal start a step is not in it either: whoever changes something there that a step can notice raises `KEY_SCHEMA` in `formats.py`.
`build` and `pack` steps run in the build image (`seal.py`, `pipeline/image/README.md`), and `image` is its digest; `PIPE_SEAL=none` runs them
outside it, and then no `effect` of the run gives out what they made (`INFRA`). A shard's key also holds `"times"`. A step that runs outside the image has `image = "unsealed"`; a build or pack step has `unsealed:<machine>:<12 digits>` there, so its result is
never taken on another machine, nor after this one's PATH, system packages or a program in its `needs` changed.

A dirty tree counts with its new files, as git sees them: `.gitignore` holds, and so does `.git/info/exclude` (a new file named there is
unseen). Files marked assume-unchanged or skip-worktree count. The bytes are the work tree's; where git changes them on checkout (`eol=crlf`,
`ident`), that is part of the mode. Refused: git filters (LFS), and links that lead out of the repository or an input folder.
A submodule is named by its own path without a pattern below it, and counts with its commit: all of its files are in the view, and those of the
submodules in it. It must be without changes (else `BROKEN`). One that is not checked out stops only a step that has to run (`INFRA`): what the
store has is taken all the same. A step that only wants to know the pinned commit names `PATH.commit` instead: a file that
only steps see, with the commit and a line end; for it the submodule need not be here.

### A result: `rec/<step>/<key>.json` in the store
```json
{"schema":1,"step":"…","key":"…","verdict":"FAIL","exit":1,"commit":"…","tree":"…","dirty":false,"machine":"…","class":"…",
 "image":"…","seal":"docker","began":"2026-12-25T01:35:49Z","wall_s":41.2,"cpu_s":55.0,"peak_mb":1820,
 "outputs":[{"path":"…","mode":"644","sha256":"…","size":88211}],"digest":"…",
 "tests":{"run":412,"skipped":3,"why":{"no client exe":3}},"findings":[{"test":"…","file":"…","line":88,"message":"…"}],
 "log":"sha256:…","again":"pipe run …","reused_from":null,"tries":[]}
```
`exit` is null when the step never started or did not end by itself. `seal` is `docker` or `none`. `tests` may be null. A finding always has `message`.
`tries` holds the earlier tries of the same run: `{verdict, exit, began, wall_s, peak_mb, ram_gb, view, message, log, outputs}`.
`digest` is the SHA-256 of the outputs' `[path, mode, sha256]` lines as canonical JSON. Labs add `facts controls parts health evidence`.
A lab step talks to its server over 127.0.0.1. The server needs a network all the same: without one it comes up and plays, but it waits for its Steam login
before it ends, so every stop would be a kill. A lab is therefore never sealed.

| Verdict | Exit | Meaning | |
|---|---|---|---|
| `PASS` | 0 | it ran and held | |
| `FAIL` | 1 | the thing under test is wrong: a red test, a crash, longer than `limit_s` | runs once more, alone; a build step of under a minute that others wait for at once, beside the rest |
| `UNSURE` | 2 | no answer: not set up, or red and then green | a lab is played once more, beside the others; then `pipe accept` |
| `INFRA` | 3 | machine, disk, memory limit, network | at most two retries. A step over its own memory limit gets one retry with 1.5 times the memory, then FAIL |
| `BROKEN` | 4 | the step itself is wrong: bad file, unknown option, an undeclared input, an output that is not declared | no second try |
| `STOPPED` | 5 | somebody stopped it | not a result |

The command ends with the exit of the worst step, in this order: STOPPED, FAIL, BROKEN, INFRA, UNSURE, PASS.
The second run of a red step sees the whole repository. Green there and red again with its declared files means that an
input is missing in `src`: `BROKEN`. Green both times: `UNSURE`, and its `findings` name what was red the first time. Red again: `FAIL`.
A lab that gave no answer (its server was slow, or all facts held and the server ended badly when it was asked to stop) and passes the second time is
`PASS`, with "no answer the first time" and the reason among its findings; `status` names it too. No answer both times: `UNSURE`.
A red try is never forgotten: red and then `UNSURE` or `INFRA` is `FAIL`, and it counts after the run was stopped or killed too. A new run that
is green where the last result for the same inputs was red is `PASS`, with "red before with the same inputs" among its findings and in `status`.
What somebody accepted counts as passed; `status` lists it, and the check's PASS line names the step, the reason and the person.
A red step whose name begins with `gate-` stops the run, unless `--keep-going`.

`execute.Engine` takes three functions from the command that starts it. `before(step)` is asked right before each step; a text stops the run
with it (`STOPPED`, the same command goes on later). `after(step, verdict)` is told how each step ended. `excuse(result, findings)`
may answer a `FAIL` or `UNSURE` with `{reason, by}` that somebody wrote down before: it then counts as accepted, and every screen shows it.

### The store and a run
```
store/  format  blob/<aa>/<sha256>  rec/<step>/<key>.json  part/<name>/<digest>/  cache/<name>/<image>/  tmp/  lock/  cap
run/    plan.json  journal.jsonl  lock  alive  accept.jsonl  steps/<step, "/" as "~">/{log.txt,result.json,tries.json}
```
`version` in `plan.json` and `status --json` is the release that the commit is made for: the newest data file in it, or null.
`log.txt` is the newest try's and grows while it runs. `tries.json` is there while a step waits for another try. `alive` is locked while anything
of a step may live.

After a run the store is tidied: the blobs unused for longest go while all of them are over 60 GB (or the number in `cap`), a cache goes as a
whole when no step used it for two weeks, or the one unused for longest while all are over 40 GB. What was used in the last day stays. While the
drive has less than 60 GB free, that is two hours for blobs.
`part/` belongs to the labs.

`PIPE_TRUST=release`, set by the door for a release, uses `rec.release/` and `cache.release/`: a release takes only results that releases
made. Every other run may read those too, and writes beside them. The blobs are one set, since each is checked by its hash. The run's plan says so
(`trust`), and a folder that a run made outside this lane is not released.

Everything is written under a temporary name, synced and renamed. A blob's hash is checked on every read; a damaged one is a
miss. `build`, `pack` and `fetch` results are taken from the store. Checks, labs and effects run each time. `--fresh` takes nothing from the store and gives each step
empty object caches, in the run's folder.
The step with the longest way behind it starts first. One that does not fit lets smaller ones pass for 10 seconds; then what runs has to
end for it. The same command again while a run is unfinished goes on with that run, and what ended in it stays ended.

Journal lines: `{"schema":1,"t":"2026-12-25T01:35:49.123Z","ev":"…", …}`. The last line may be torn; a reader skips it.

| `ev` | More fields |
|---|---|
| `begin` | `run target commit tree dirty machine class pid cores ram_gb` (again on every resume) |
| `start` | `step key try cores ram_gb view` (`declared` or `whole`) `held` (`[cores, GB]` held back for it) |
| `end` | `step key verdict wall_s message` (only the final verdict of a step) |
| `again` | `step verdict message` (a try that another one follows) |
| `take` | `step key from` (a stored result) |
| `skip` | `step because` (steps that did not pass) |
| `accept` | `step key reason by` |
| `done` | `verdict exit wall_s message` (what stopped the run: a signal, its door, `pipe undo`; else empty) |
| `stage` | `stage files` (with `--stages`: this stage was listed, and so many files are there now) |
| `helper` | `name state cores ram_gb message` (`joined` or `gone`) |
| `send` | `step to` (after `start`: it runs on that helper) |
| `wait` | `step for` (an effect waits for the machine that runs them) |
| `cold` | `step answer message` (`same` `alike` `different` `unknown`, against the release) |

### Checks run on the host

Every check currently runs outside the build image, including checks marked `class = "pure"`. Its source folder contains only
declared files, but its program can still read absolute paths, the network, the clock and tools outside `needs`. The same key
and package versions cannot establish that these inputs stayed the same. The engine runs these checks on every new run and
takes no check results from either store. It can still compare counts for pure checks with matching programs. Fewer tests
or more skips than on a recorded pass make the answer `UNSURE`.

Full checks and final checks use `--again-checks` automatically, including with an older door. They still take builds from
the store. A release refuses a pre-freeze run whose journal shows a check taken from the store. Resuming an interrupted
run keeps steps that already ran in that run. `--fresh` also rebuilds from scratch.

## A build that still runs

`pipe run TARGET --input release=DIR --stages LISTS` begins while something else still makes the files in DIR, stage by stage. When the files of a
stage lie in DIR under their final names, their maker writes `LISTS/<stage>.json` (under another name, then renamed):
```json
{"schema":1,"stage":"runtime","commit":"…","inputs":{"release":[["runtime/kiln-runtime-1.0.zip","644","<sha256>"]]}}
```
The engine looks there every second. Only listed files exist for it. When a step starts:

| The step | starts when |
|---|---|
| has `deps = ["stage:runtime", …]` | these stages are listed. It must name every stage whose files it reads: one that turns out to have started too early ends the run (`BROKEN`), and the message names the file |
| only reads the one file that its `discover` found | that file is listed |
| reads nothing of an input folder | at once |
| anything else | every `[stage.NAME]` of `steps.toml` is listed |

Without `--stages` the `stage:` words mean nothing, and they are not in the key: the steps, keys and lines are those of a run on the finished folder.
A listed file never changes. One that does, that is not what its list says, or that no stage has listed once all are there, ends the run
(`INFRA`). `--early-cores N` promises steps only N cores until the last stage is listed. The same command again goes on with the run, as always; after an answer too:
what passed stays as it is while its files are the same, what was red runs again.
A red step is told at once and has its second try, alone, when the last stage is listed: before that the build itself may be what makes it red. A run that
the build ended keeps that word (`BROKEN`, `INFRA`) even with a red step in it, since nobody knows whether those files are the final ones.

## A run that makes the folder itself

```toml
[stage.runtime]
why   = "the runtime zip and the launcher's download"
steps = ["runtime-zip", "runtime-pack"]                    # outputs under release/ become files of that input
files = ["release/runtime/kiln-runtime-{plain}.zip", "release/runtime/kiln-runtime-{plain}.tar.zst"]     # known beforehand: what a `discover` finds
```
A target that has the steps of all stages in it (`release`) needs no `--input` for the folders that they make, and refuses one. When the steps of a stage have
passed, their outputs below `release/`, `symbols/`, … are laid into the run's own folder, and the checks of that stage start in the same run, by the rules
of the table above; their keys are those of a run on the finished folder. `files` with `{version}`, the version of the newest data file, `{plain}`, the same without a test build's `-beta.N`, and `{SUBMODULE.commit}`, the first 12 digits of the commit
it is pinned to, are there for the names: which steps there are must be known when the run begins, since the door holds the run against its plan. A discover that finds another file
ends the run (`BROKEN`). `pipe run release-checks --input release=DIR` looks at a finished folder as before.

What such a run builds is the release of the newest data file. Its `[build]` table and its version are all that the steps learn about it
(`release.build_values`: `KILN_RELEASE_NAME`, `KILN_NEXUS_ENABLED`, …; a step names what it reads in `env`). A build that only tries the pipeline is signed with
made-up keys: `[test_keys]` holds their public halves, the checks of the signatures use those, and `pipe run release:VERSION` refuses such a data file. The engine sets these and nothing of the machine's
own, so every machine of the run has the same keys, and anyone with the commit can work them out again. Before the first step it wants the data file, the notes
and every place that names the version in order; it signs and delivers nothing of a checkout with changes that are in no commit, asks for the hold before every step, and `[[accept]]` counts as when publishing. `pipe plan release` shows
all that with the open sign-offs, and says `NOT A FRESH MACHINE` when a commit that is not in this release, or an uncommitted change, has run there before.

Before a stable build starts, `gate-api-record` confirms the tags from `kiln.remote` in `kiln.repo`. It checks the predecessor,
the package pinned by `api-baseline` (also used by `api-compat`) and the registry freeze. If the previous release had no SDK,
`build.releases` in the private file names the parent of the retained `kiln-VERSION` folders that prove it shipped the launcher and runtime alone.

For `1.0.0-beta.N`, use matching notes and data files, `channels = ["beta"]`, an empty `nexus.files` list and the preceding release in
`build.after`. Its SDK packages carry the full beta version and build stamps end in `.beta.N`. The SDK stays out of the web upload
unless the data file sets `sdk_site = true` above the tables. That choice needs `words.beta_sdk` in the private file, a list of private
words outside the repository. Only this beta's download folder gets its SDK. The site links and other channels stay where they are.

The direct launchers wait for the signed runtime zip and its compressed download. They embed only the pin. The Nexus launchers
carry the zip. For a finished folder, `check-runtime-pack` recovers the pin from both files and the release name, verifies
the contents independently and has the Rust tool rebuild the zip byte for byte. The updater checks compare the launchers with that pin.
Only the door's build for `run release:VERSION` sets `KILN_LAUNCHER_RELEASED` through the engine. A rehearsal leaves it unset.

## Several machines

One machine is always enough. With `--post DIR` a run has a **door**: a program on a machine of ours that keeps the bucket's key, picks
machines, and is not part of this repository. Engine and door only exchange files in the post box DIR (`post.py`), which `pipe talk`
carries over any connection. The connection, the door and every helper may go away at any time; the run goes on with what is left.

- **The shared store** (`shared.py`) is an S3 bucket: `blob/ rec/ pack/ incoming/`. A machine never has a key. It asks for addresses that
  are signed for one object and a short time: reading a named blob, or writing `incoming/<run>/<sha256>`. The door checks the hash,
  copies into place and writes the record. Every read is hashed again here; a wrong blob is a miss, an alarm, and the door is told.
  A result is taken on another machine only if its step ran in the image (or is a `fetch`, whose file must have the SHA-256 the step names).
  What comes from there or from a helper is checked before it is laid out: plain paths inside the folder, no link out of it, the sizes that were said,
  and never more than the disk has room for. A helper checks what it is given to work with in the same way, and holds a download against the SHA-256 in
  its own `steps.toml`: the machine that signs runs a program out of one.
- **The build image** (`saved.py`): a machine without it takes it from the shared store (`docker save | zstd`, its SHA-256 checked before
  `docker load`); then `image.py build` compares what Docker has with `built.toml`, and builds it if it is another one or none.
- **Helpers** (`far.py`, `work.py`): `pipe work TARGET` on another machine with the same commit. For a `pipe check` the target is `check:full`,
  another tier, `check:ID+ID`, or `check:changed` with the `--base COMMIT` of the run. It gets a step when there is no room for it at home, or
  when home does not offer what it needs. Never: steps with input folders, second tries of red steps, unsealed builds. It works out the
  key itself and refuses another one. Silent for 60 s (`PIPE_HELPER_SILENT_S`): given up, its steps run at home, which counts as no try.
  Without a word from the run for 300 s (`PIPE_HOME_SILENT_S`) it ends itself. A step whose machine or job is being ended under it gave no answer:
  it is not red. The folder of a killed helper goes when the next `pipe work` or
  `pipe unit` starts on that machine; post boxes, checkouts and scratch folders of dead engines go after 14 days.
- **Effects** run on the helper with `--kinds effect --has pc`. Until it is there they wait, at most two hours (`PIPE_PC_WAIT_S`); then `INFRA`, and the same
  command goes on later. If that machine is started anew in the middle of an effect, the effect is run again: **an effect must stand being
  repeated, and first read back what is there.** The same machine does a step only once at a time, and an effect that was green there not again,
  also when a run that was moved asks a second time.
  Its log and its messages leave that machine without what the private file says, folders, addresses and accounts: `[site.remote]` stands for the value
  (`release.places`). The log as it was written stays in the store of that machine; its journal says where.
- **`pipe unit`** gives the engine a checkout and a systemd unit of its own and waits. It can be started again and finds the engine;
  an engine that died without an answer is started again, at most three times in all. Its own exit is 0 once there is an answer.
  A unit that everybody forgot ends after 8 hours (`PIPE_UNIT_MAX_S`), as if it was stopped. `systemctl stop` and `restart` on the unit itself are
  refused, because Ubuntu's daily update restarts services; the door's `stop`, or stopping its slice, ends it. The door may also say `pipe hold --post DIR …`: with
  `--post` that is this command, without it the hold of a release.
- **A machine whose jobs have a memory limit together** (`slices.py`): the system's slice `kiln-jobs.slice` (`PIPE_SLICE`, empty = off) has a
  `MemoryMax`, and `sudo -n` works. There the engine is a unit of the system, with the uid of whoever started it, in a slice of the run's own,
  `kiln-jobs-pipe_<unit>.slice`; the steps' scopes and the sealed steps' containers lie in it too. The end of the unit, whatever it was, ends the
  slice with everything in it. The engine gives out no more memory than the limit allows. If all jobs together reach it, the kernel ends the
  biggest process, a step before its engine, and that is `INFRA`, not red. A pipe that is started in a job of such a machine puts its scopes
  into that job's slice. The containers that a step starts by itself go there too: with `needs = ["docker"]` and
  without the seal it finds `shims/docker` first on its `PATH`, which adds `--cgroup-parent` to `docker run`, `create` and `build`. Not to `docker compose`, and not to a builder that
  buildx starts (its own option does nothing where Docker uses systemd): `docker run` one, as `server-image.sh` does.
- **What a run is worth**: the door writes `"door": {"trust": "release" or "", "exit": N}` into the `plan.json` that it keeps: whether the run took its files only from
  what releases made, and how the door ended it (`null` until then). Everything else there is what another machine says. A release counts a run that a door brought only with
  `release` and 0 (`known.py`); in the folders of `build.runs` a run without this field counts for nothing.
- **The machine of a run is lost**: the same command on another one, with the same door, goes on. Builds come from the shared store. The door
  tells what was found before (`before`): a red or unsure step keeps its answer, a red try still counts, an effect that happened is not done
  again, a check that passed keeps its answer. So a full check that ended `UNSURE` ends in moments after `pipe accept`: the same command goes on with it. A step that was red in an earlier run with the same inputs says so.
- **The cold proof**: an empty store, no effects (their results are taken from the release), then every output is held against the release's:
  bytes first, then `tools/release/lib/compare_release.py`. One `different` makes the run `FAIL`.
  With `--same-bytes` nothing less than the release's bytes is enough: `alike` and `unknown` make it `FAIL` too, and a check whose files another
  step makes something of or delivers (the server image) is held to its files, not only to its answer. A step that takes in what changes from day to day writes
  down what it took, as `ingredients.txt` among its outputs. This run gives it the release's list as `$PIPE_AGAIN`: it takes exactly that,
  or says `INFRA` when it cannot be had any more, which is `unknown` here, not `different`.

The post box: `out/<n>.json` to the door, kept until it says `ack`; `in/<n>.json` from it; `door` (its time: when the door was last heard;
over 20 s ago means away; an engine waits up to 30 s for its first word), `lock`, `pipe`, `run`, `end.json`. Every message has `"schema": 1`. `pipe talk` writes and reads one JSON object a line:

| To the door | |
|---|---|
| `{"mail": n, "message": {…}}` | a message; answer `{"ack": n}`, to a question only after its answer: a door that dies before is asked again |
| `{"plan": {…}, "folder": "…"}`, `{"journal": bytes, "text": "…"}`, `{"result": {…}, "log": "…"}` | the run, as it goes (`log`: of a step that is not green, the end of what each of its tries printed); `--begin BYTES` goes on where an earlier connection ended |
| `{"engine": "works" or "none", "end": {"exit": 1, "error": "…"}}`, `{"beat": 1}` | |

| Message | Answer or effect |
|---|---|
| `{"ask": "find", "id", "step", "key"}` | `{"re": id, "record": {…} or null}`: only if every blob of it is there |
| `{"ask": "get", "id", "blobs": [sha]}` | `{"get": {sha: address or null}}` |
| `{"ask": "put", "id", "blobs": [[sha, size]]}` | `{"put": {sha: {"url", "headers"} or null}}`; null: it is there already |
| `{"ask": "keep", "id", "blobs": [[sha, size]], "record", "pack"}` | `{"kept": [sha], "refused": {sha: why}}` |
| `{"ask": "packs", "id", "name", "image"}` | `{"packs": [{"sha256", "size"}]}` |
| `{"ask": "times", "id", "steps", "class"}` | `{"times": {step: seconds}}` |
| `{"ask": "usage", "id", "steps", "class"}` | `{"usage": {step: [peak MB, cores busy]}}`: what its last passes took on such a machine, else on any |
| `{"ask": "made", "id", "steps"}` | `{"made": {step: the result the release used}}` |
| `{"ask": "before", "id"}` | `{"results": [result], "events": [journal line], "red": [result]}`: what this run found on machines it is no longer on, and red results of earlier runs. A door that has something to tell takes no green end from an engine that never asked |
| `{"ask": "accepts", "id"}` | `{"accepts": [a line of accept.jsonl]}`: what a person accepted in this run before |
| from the door: `{"accept": {…}}`, `{"stop": 1}` | the same, while the engine works; the engine ends what runs and ends itself (`STOPPED`) |
| `{"damaged": sha}` | the door removes that blob and the records that name it |
| `{"to": helper, "do" or "beat" or "stop": …}` | goes to that helper's post box without `to` |
| from a helper: `beat` (every 2 s, with the steps it has), `ended`, `refused`, `bye` | goes to the run's post box with `"from": helper`, which the door adds |

Any answer may be `{"re": id, "no": "why"}`: then the engine does without.

### No check is forgotten

`complete.py` (the entry `catalogue`) fails when a file that looks like a test, or a tool that takes `--check`, belongs to no entry
of `pipeline/checks`. It belongs to one that discovers it, names it in `run` or `covers`, or whose scripts name it. The rest stands in
`pipeline/checks/not-a-check.toml`: `schema = 1`, `[files]`, `"pattern" = "the reason, a sentence"`. A line there that matches nothing,
or a file that an entry discovers or names, is a finding too; a script that only names such a file does not count.

### Quarantine

`pipeline/checks/quarantine.toml` holds `[[quarantine]]` rows: `step` (one step, no pattern), `test` (as the step's report names it; without it the
whole step is meant), `owner`, `reason`, `since`, `until` (at most 14 days later). `pipe check` runs such a step like any other and shows its red,
but it counts as accepted, with the row's reason and owner. Another red test beside the one in the row, a crash, or a step that is `BROKEN` or `INFRA`
is not covered. After `until` the red counts again, and `catalogue` fails until the row is gone. New dates bring no more days: the 14 are counted from the first row
for that step in the file's git history, and begin anew only when the last quarantine has been over for 14 days. At most 10 rows; a wrong row stops every `pipe check`.
A check of a finished release takes none: that is an `[[accept]]` line in the release's data file.

## A release

Everything about one release is data. The steps (`pipeline/checks/publish.toml`, `pipeline/run/publish-*.sh`) are the same every time.

| File | Holds | Format |
|---|---|---|
| `docs/kiln/release-notes/VERSION.toml` | what a person decides about this release: channels, headline, the Nexus texts, `hold`, `[[sign_off]]`, `[[accept]]` | `tools/release/release.example.toml` |
| the private file, outside every repository, named by `KILN_RELEASE_PRIVATE` | hosts, folders, commands, word lists, and the files that hold logins | `tools/release/private.example.toml` |
| `receipt.json` | what was checked, from which commit, and every file's SHA-256. Its id is its own SHA-256 | below |

```sh
pipe plan release:VERSION                            # before anything is built, on the commit that will be
pipe run release:VERSION                             # builds it where the private file says (build.start), then all that comes before "go"
pipe go VERSION --receipt 0123456789ab

pipe run publish-ask --input release=DIR             # asks every real service once and changes nothing
pipe run release:VERSION --input release=DIR --input image=DIR --input symbols=DIR --input relay=DIR       # with folders that are there already
```

0. **`pipe plan release:VERSION`** needs the commit alone. It exits 1 for a fault in the data file, the notes, a place that names another version or API number,
   or an API index that is not in the release form (`check-version-places`, which takes the version from the newest data file, so a build can have it as its first step), and shows every sign-off as there or open.
   With the private file it also looks for the words of `check-commit-words` in the messages that the remote does not have yet and in the notes.
   Then it says in words what each step will do, what it leaves out for this release, from where on it is public, who may say go, and what nobody can take back.
1. **`pipe run release:VERSION`** takes the folders from `build.to`/VERSION or, if they are not there, looks for those words and lets `build.start` build them: that is the target `release`, on
   this machine or, through a door, on others ("A run that makes the folder itself"). Then it asks whether a whole green run of `release-checks` and one of
   `release-gate` (the labs) saw exactly this content; a run of `release` is both (`known.py`): it works out the key of every step of that run again, from the run's commit
   and the hashes of the files as they are now. One changed byte, one file more, a check that was left out, that came later, or that is red and not accepted: refused.
   So is a run whose `[[accept]]` this checkout's data file has no more. For a folder that no known run made it says so, and goes on. The runs
   of this machine count, and those in `build.runs`. By hand: `pipe run release-checks --input release=DIR`, and the same with `release-gate`. Then come `pc-checks` (what only the machine that signs can look at: that every signature is one of its own,
   and the search for its real secrets) and `publish-checks`, the receipt, and `publish-ready`: the closing commits (made, not pushed), the draft on
   GitHub, the download folder under a hidden name, the site staged, the Nexus texts and archives, and what was out before (for undo). HEAD must be the commit that was built
   plus commits that change only `docs/`, `tools/`, `pipeline/` and `agent/`. The same release gives the same receipt, so the command can be repeated.
   One thing of it can be seen: the branch on GitHub, with the commits and the notes.
2. **`pipe go VERSION --receipt ID`** publishes exactly those files. Another build has another receipt, so an old "go" can't publish it. First the ground is compared
   with the receipt (the files themselves, Kiln's main, both sites, the live page, the release's channels, the day); then folder, GitHub, the channel manifests (public from here), and everything else side by side.
   Before the first channel moves, both runtime downloads must answer at their full size on both hosts. The draft and published GitHub
   release must hold their receipt digests. An installed launcher asks for its runtime at the address of its own release, however old that is:
   what `host.tidy` moves away must go on answering there, whole and by ranges (on frostdev.io the web server reads it from the archive).
   Without `--receipt` it only takes a patch, and only when the private file has `standing_go = "patches"`.
3. **Finished** is a release when every step of `[target.publish]` was read back. Anything that was left out, red or forgotten is `open` in `pipe status VERSION`.

**Only these commands publish.** `pipe run` refuses the effects of `publish-ready`, `publish` and `publish-undo`, as targets and as single steps, whatever is given with it:
started that way nobody would have said go or signed off, and only the manifests step looks at the hold by itself. One step alone is `pipe go VERSION --only STEP`. Checks that wait for none of these effects run with `pipe run` like any other. `run release:VERSION`, `go` and `undo` work
on the machine that has the private file, without `--post`: a door and its helpers build and check what goes into the folders, and take no part in publishing them.

**The hold** wins over every go until the first channel manifest is out: `pipe hold`, or `hold = "…"` in the data file on the disk. `go` asks before every step,
and the manifests step asks once more right before each file; that question and the line "public" in the ledger are one, so a hold is in time or is told that it is not.
Before "go" it stops `pipe run` at the first step that sends something out, and one in the data file already stops the build (`pipe run release`: nothing is built). What
should only wait for a person's word before "go" is an open `[[sign_off]]`. A stable release is a pre-release on GitHub until the manifests step, since GitHub's "latest" is the stable channel.

**A release for the beta channel alone** (`channels = ["beta"]`, a version like `1.0.0-beta.2`) moves the beta manifests, the feed's beta line and the image's beta tag, and nothing else:
`release.py`, `left_alone`, lists what is not done for it, and the plan says so. Its manifests and signatures call it `1.0.0+beta.2`. Its SDK stays out of the download folder.

**Once it is public** nobody can prepare it again, so `go` always goes on: a branch that moved gets a merge, never a forced push; a channel that names a newer release is left alone, and so
is all that follows the channels (feed, image tags, Nexus); a site that somebody else put live stays, and the step says what to do by hand.

**Sign-offs** are what the release waits for from a person: `[[sign_off]]` in the data file names a file in the release's private folder (`<state>/VERSION/`) and what it must say.
`{commit}` stands for the first 10 digits of the commit that was built, so an OK for an older build does not count. While one is open, `go` can't be given, also not by a
standing permission. `sign_off = []` says that there is none; leaving it out is a fault.

**Killed, stopped, red:** start the same command again. Each step looks first (`--look`), acts only on what is missing, and is read back (`verify`). Before a Nexus upload,
which nobody can take back, the page's number of versions is written down; the next try compares it and knows whether the upload arrived.

**`pipe undo VERSION`** stops a go that runs, puts the manifests back, then GitHub's release (a draft again), the image tags, the site, the feed and the links; only where they still
name this release. It says what it can't take back, and ends with 2 when the build that players are offered now lacks files on the web server.

**Exceptions** name one check, one file, one finding in the check's own words, and a reason. Anything else that the check finds in that file is red as before, and so are the same words
a second time. `pipe accept STEP --release VERSION --reason "…"` writes one for each thing that a red check found. Read them before you commit them.
**A red step of the full check** (`pipe check --full`, or `--base vLAST`) gets one line with `key` in place of `file`: `pipe accept STEP --run RUN --release VERSION --reason "…"`. It stands for that step
with exactly those inputs, whatever it found, so the run counts as it is and is not repeated. It counts only when every red step in it has such a line, whoever was unsure was accepted, and nothing was
left out behind a red one. The checks of the finished folder never take a line with a key.
What one red try found and the next one did not has to be in a line too. A check that was cut off, crashed, or was red once without a finding is never accepted this way.

**In a step's script**, `publish-lib.sh` gives the release (`$V $API $BUILD $TOP $CHANNELS …`), the private values (`$P_host_root` for `host.root`) and `need host.root`, which ends
the step with a clear text when the private file has no such value. A script defines `look` and `act` and ends with `effect "$@"`; a step from before "go" ends with `prepare "$@"`
and only looks while a go runs. A new step also needs its line in a target of `pipeline/checks/publish.toml`; a test says so.

The receipt: `{schema, kind, version, made, day, commit, top, tree, api, release, go, notes, ground, steps, checked, before_freeze, pc-checks, files, inputs}`. `before_freeze` names the two checks of the commit
that a release asks for before it is built: `pipe check --full`, and `pipe check --base vLAST`, which brings the tier `touched` for everything since the release before (`--full` takes no
`--base`). A green full run counts for both when it includes every check that `--base vLAST` would select at that commit.
They run on other machines, whose runs are found in the folders of `build.runs` in the private file. Without a green one on the commit that was built, or on a later one of the release,
`pipe run release:VERSION` ends red before anything is signed, and says what the newest runs lack and how to start one (`build.check`). A release that has to go without says why in its data file:
`unchecked = "…"`; that line is in the receipt. A run on this machine counts only with `PIPE_TRUST=release`. What was red in such a run and accepted
(by a person, the quarantine, or an `[[accept]]` that the data file still has; for a red step, one with its key) is said, and is in the receipt as `excused`. `checked` is `[{run, target, commit, steps}]`:
the runs that saw the folder whole, one for the checks and one for the labs, or one alone; if a run made the folder, its `steps` are the whole way there from the sources. `steps` are those of `publish-checks`. `commit` was built, `top` was checked and is pushed; `release` is
the data file; `go` says who may say go; each row of `steps` has `step kind key digest takes verdict class image env began wall_s built reused_from accepted` (`takes`: the digest of the part, where a step takes only a part of
another's outputs), each row of `files` and `inputs.NAME`
`path mode sha256 size`. No machine, folder, address or person is in it: it goes to GitHub and into the download folder. So a step whose environment holds a path of the machine has `env = null`.
`pipe prove` works out every other key again from the two commits and the receipt, says how many it takes as said, and reads again what this store still has of the steps that made the folder. A reason given to `pipe accept` is in it, word for word.

The ledger, `<state>/VERSION/ledger.jsonl`, has lines like the journal's: `receipt prepare ready go step public finished undo undone hold lift`. One command at a time works on a release;
`undo` and `hold` don't wait for it.

## The functions others call
```python
graph.load(tree, inputs) -> Graph            # inputs: {name: keys.Folder}. Graph.steps[name] is a Step; graph.parse/expand take plain texts and paths
keys.Tree.of(repo) ; tree.read(path)         # commit, tree id, dirty, files {path: (mode, blob)}
keys.Tree.at(repo, commit, scratch)          # the same for a commit that is not checked out
store.Store(root).put_file(path) .put_bytes(data) .get(sha) .read(sha) .put_result(r) .result(step, key) .last(step) .lay_out(result, folder)
formats.new_result(step=…, key=…, verdict=…, …) ; formats.check_result(r) ; formats.Journal(path).write(ev, **fields)
execute.run_step(step, view, out, limits) -> Ended      # starts a step that is not sealed
seal.Seal(tree.files).run_step(step, view, out, limits) -> Ended      # starts one that is, in the build image
```
`seal.Seal` refuses `limits.net`: only a `fetch` has a network, and it is never sealed. `view` has `src`, `dep`, `inputs` (folders); `limits` has `cores ram_gb limit_s env caches log tmp home report stop net alive parts`; `Ended` says how it
ended and what it used. Whatever starts the step holds a shared `flock` on the file `limits.alive` (if there is one) until nothing of the step lives.
See `execute.py`.
