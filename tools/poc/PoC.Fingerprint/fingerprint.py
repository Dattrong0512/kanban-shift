"""PoC-Fingerprint (D6): workspace content fingerprint = git tree hash computed through a temporary index.

usage: python -I fingerprint.py <work-root> <results.json> [--sizes 20000,100000]
Creates throw-away repos under <work-root> (keep it outside OneDrive). Never touches any real repository.
Harness only — production implements the same git invocations in C#.
"""
import hashlib, json, os, shutil, stat, subprocess, sys, threading, time, random

def rmtree(path):
    """Windows-safe delete: git marks pack/loose objects read-only."""
    def onexc(func, p, exc):
        os.chmod(p, stat.S_IWRITE); func(p)
    if os.path.exists(path): shutil.rmtree(path, onexc=onexc)

ROOT, OUT = sys.argv[1], sys.argv[2]
SIZES = [int(x) for x in (sys.argv[sys.argv.index("--sizes") + 1] if "--sizes" in sys.argv else "20000,100000").split(",")]
ENV = dict(os.environ, GIT_TERMINAL_PROMPT="0", GIT_CONFIG_NOSYSTEM="1", GIT_AUTHOR_NAME="poc", GIT_AUTHOR_EMAIL="poc@example.invalid",
           GIT_COMMITTER_NAME="poc", GIT_COMMITTER_EMAIL="poc@example.invalid")

def git(repo, *args, env=None, check=True):
    r = subprocess.run(["git", "-C", repo, *args], capture_output=True, text=True, encoding="utf-8", env=env or ENV)
    if check and r.returncode != 0:
        raise RuntimeError(f"git {' '.join(args)} failed: {r.stderr.strip()}")
    return r.stdout.strip()

def gitdir(repo):
    return os.path.normpath(os.path.join(repo, git(repo, "rev-parse", "--git-dir")))

def fp(repo, strategy="read-tree", index_path=None):
    """Return (tree, ms). strategies: read-tree (SPEC D6), copy-index, persistent (index_path reused)."""
    gd = gitdir(repo)
    idx = index_path or os.path.join(gd, f"ks-fp-{os.getpid()}-{threading.get_ident()}.index")
    env = dict(ENV, GIT_INDEX_FILE=idx)
    t = time.perf_counter()
    if strategy == "read-tree":
        if os.path.exists(idx): os.remove(idx)
        git(repo, "read-tree", "HEAD", env=env)
    elif strategy == "copy-index":
        shutil.copyfile(os.path.join(gd, "index"), idx)
    elif strategy == "persistent":
        if not os.path.exists(idx):
            shutil.copyfile(os.path.join(gd, "index"), idx)
    git(repo, "add", "-A", "--", ".", env=env)
    tree = git(repo, "write-tree", env=env)
    ms = (time.perf_counter() - t) * 1000
    if strategy != "persistent" and os.path.exists(idx): os.remove(idx)
    return tree, ms

def sha_file(p):
    with open(p, "rb") as f: return hashlib.sha256(f.read()).hexdigest()

def new_repo(name):
    repo = os.path.join(ROOT, name)
    rmtree(repo); os.makedirs(repo)
    git(repo, "init", "-q", "-b", "main")
    git(repo, "config", "core.autocrlf", "false")
    return repo

def write(repo, rel, data, mode="w"):
    p = os.path.join(repo, rel); os.makedirs(os.path.dirname(p) or repo, exist_ok=True)
    with open(p, mode, newline="" if mode == "w" else None) as f: f.write(data)

# ------------------------------------------------------------------ correctness
def correctness():
    repo = new_repo("correct")
    write(repo, ".gitignore", "bin/\n*.log\n")
    write(repo, "src/app.cs", "class A {}\n"); write(repo, "src/Foo.cs", "class Foo {}\n"); write(repo, "docs/readme.md", "# hi\n")
    write(repo, "data.bin", "\x00\x01\x02", "w")
    git(repo, "add", "-A"); git(repo, "commit", "-qm", "init")
    head_tree = git(repo, "rev-parse", "HEAD^{tree}")
    gd = gitdir(repo); idx_hash = lambda: sha_file(os.path.join(gd, "index"))
    base, _ = fp(repo)
    res = {"cleanEqualsHeadTree": base == head_tree}
    checks = []
    def case(name, mutate, revert, expect_change=True):
        before_idx = idx_hash()
        mutate(); t1, _ = fp(repo)
        revert(); t2, _ = fp(repo)
        checks.append({"case": name, "changed": t1 != base, "expectedChange": expect_change, "revertRestores": t2 == base,
                       "realIndexUntouched": idx_hash() == before_idx, "ok": (t1 != base) == expect_change and t2 == base})
    p = lambda rel: os.path.join(repo, rel)
    case("modify tracked", lambda: write(repo, "src/app.cs", "class A { int x; }\n"), lambda: write(repo, "src/app.cs", "class A {}\n"))
    case("delete tracked", lambda: os.remove(p("docs/readme.md")), lambda: write(repo, "docs/readme.md", "# hi\n"))
    case("add untracked", lambda: write(repo, "src/new.cs", "class N {}\n"), lambda: os.remove(p("src/new.cs")))
    case("ignored file (bin/, *.log)", lambda: (write(repo, "bin/out.dll", "x"), write(repo, "trace.log", "y")), lambda: (shutil.rmtree(p("bin")), os.remove(p("trace.log"))), expect_change=False)
    case("rename", lambda: os.rename(p("src/app.cs"), p("src/main.cs")), lambda: os.rename(p("src/main.cs"), p("src/app.cs")))
    case("case-only rename Foo.cs→foo.cs (core.ignorecase)", lambda: os.rename(p("src/Foo.cs"), p("src/foo.cs")), lambda: os.rename(p("src/foo.cs"), p("src/Foo.cs")), expect_change=None)
    case("empty directory", lambda: os.makedirs(p("emptydir")), lambda: os.rmdir(p("emptydir")), expect_change=False)
    case("CRLF instead of LF (autocrlf=false)", lambda: write(repo, "src/app.cs", "class A {}\r\n"), lambda: write(repo, "src/app.cs", "class A {}\n"))
    case("same content rewritten (mtime only)", lambda: write(repo, "src/app.cs", "class A {}\n"), lambda: None, expect_change=False)
    case("staged change in REAL index only, then reverted on disk", lambda: (write(repo, "src/app.cs", "staged\n"), git(repo, "add", "src/app.cs"), write(repo, "src/app.cs", "class A {}\n")),
         lambda: git(repo, "reset", "-q", "src/app.cs"), expect_change=False)
    case("binary modify", lambda: write(repo, "data.bin", "\x00\x01\x03"), lambda: write(repo, "data.bin", "\x00\x01\x02"))
    # case-only rename: report what really happens instead of asserting
    for c in checks:
        if c["expectedChange"] is None: c["ok"] = c["revertRestores"]
    res["cases"] = checks

    # autocrlf=true: CRLF working copy of an LF-committed file should NOT change the fingerprint
    git(repo, "config", "core.autocrlf", "true")
    write(repo, "src/app.cs", "class A {}\r\n"); t, _ = fp(repo)
    res["autocrlfTrue_CRLFworkingCopy_sameAsBase"] = t == base
    write(repo, "src/app.cs", "class A {}\n"); git(repo, "config", "core.autocrlf", "false")

    # worktree: fingerprint inside a linked worktree uses that worktree's gitdir
    wt = os.path.join(ROOT, "correct-wt"); rmtree(wt)
    git(repo, "worktree", "add", "-q", "-b", "PROJ-1-sua-loi", wt)
    wt_base, _ = fp(wt); write(wt, "src/app.cs", "wt change\n"); wt_changed, _ = fp(wt)
    main_after, _ = fp(repo)
    res["worktree"] = {"cleanEqualsMain": wt_base == base, "changeDetected": wt_changed != wt_base, "mainUnaffected": main_after == base,
                       "tmpIndexLivesIn": os.path.relpath(gitdir(wt), ROOT).replace("\\", "/")}
    git(repo, "worktree", "remove", "--force", wt)

    # concurrency: 8 parallel fingerprints + a user `git status`/`git add` on the real index at the same time
    write(repo, "src/app.cs", "class A { int y; }\n")
    expected, _ = fp(repo)
    outs, errs = [], []
    def worker():
        try: outs.append(fp(repo)[0])
        except Exception as e: errs.append(str(e))
    def user():
        try:
            for _ in range(5): git(repo, "status", "--porcelain"); git(repo, "add", "docs/readme.md")
        except Exception as e: errs.append("user: " + str(e))
    ts = [threading.Thread(target=worker) for _ in range(8)] + [threading.Thread(target=user)]
    [t.start() for t in ts]; [t.join() for t in ts]
    res["concurrency"] = {"parallel": 8, "allEqual": len(set(outs)) == 1 and outs[0] == expected, "errors": errs}
    write(repo, "src/app.cs", "class A {}\n")

    # side effect: blobs for modified/untracked files are written to .git/objects
    before = git(repo, "count-objects", "-v")
    for i in range(20): write(repo, f"tmp/f{i}.txt", f"unique {i} {random.random()}\n")
    fp(repo)
    after = git(repo, "count-objects", "-v")
    count = lambda s: int([l for l in s.splitlines() if l.startswith("count:")][0].split()[1])
    res["looseObjectsWrittenFor20NewFiles"] = count(after) - count(before)
    shutil.rmtree(os.path.join(repo, "tmp"))
    res["leftoverTmpIndexFiles"] = [f for f in os.listdir(gitdir(repo)) if f.startswith("ks-fp-")]
    return res

# ------------------------------------------------------------------ performance
def make_big(n):
    repo = new_repo(f"big-{n}")
    random.seed(n)
    for i in range(n):
        d = f"src/m{i % 200:03d}/p{(i // 200) % 50:02d}"
        write(repo, f"{d}/f{i}.cs", f"// file {i}\n" + ("public class C%d {{ int v = %d; }}\n" % (i, i)) * 20)
    write(repo, ".gitignore", "bin/\nobj/\nnode_modules/\n")
    for i in range(2000): write(repo, f"node_modules/pkg{i % 100}/f{i}.js", "x" * 500)  # ignored noise
    t = time.perf_counter(); git(repo, "add", "-A"); git(repo, "commit", "-qm", "init"); commit_s = time.perf_counter() - t
    return repo, commit_s

def perf(n):
    repo, commit_s = make_big(n)
    r = {"files": n, "ignoredFiles": 2000, "initialCommitS": round(commit_s, 1)}
    persistent = os.path.join(gitdir(repo), "ks-fp-persistent.index")
    def run(label, strategy, mutate=None, reps=3):
        if strategy == "read-tree" and n > 10000: reps = 1
        times, trees = [], set()
        for _ in range(reps):
            if mutate: mutate()
            tree, ms = fp(repo, strategy, persistent if strategy == "persistent" else None)
            times.append(ms); trees.add(tree)
        r[label] = {"medianMs": round(sorted(times)[len(times) // 2]), "allMs": [round(x) for x in times]}
        return trees
    counter = [0]
    def touch10():
        counter[0] += 1
        for k in range(10): write(repo, f"src/m{k:03d}/p00/f{k}.cs", f"// edit {counter[0]}\n")
    a = run("readTree_clean", "read-tree")
    b = run("copyIndex_clean", "copy-index")
    run("persistent_first", "persistent", reps=1)
    c = run("persistent_clean", "persistent")
    run("readTree_10edits", "read-tree", touch10)
    run("copyIndex_10edits", "copy-index", touch10)
    run("persistent_10edits", "persistent", touch10)
    git(repo, "checkout", "-q", "--", "."); 
    r["strategiesAgreeOnCleanTree"] = len(a | b | c) == 1
    t = time.perf_counter(); git(repo, "status", "--porcelain"); r["gitStatusMs"] = round((time.perf_counter() - t) * 1000)
    rmtree(repo)
    return r

results = {"git": subprocess.run(["git", "--version"], capture_output=True, text=True).stdout.strip(), "correctness": correctness()}
print(json.dumps(results["correctness"], indent=1))
for n in SIZES:
    results[f"perf_{n}"] = perf(n); print(json.dumps(results[f"perf_{n}"]))
json.dump(results, open(OUT, "w", encoding="utf-8"), indent=2)
print("saved", OUT)
