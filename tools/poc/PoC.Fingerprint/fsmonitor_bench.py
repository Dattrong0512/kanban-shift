"""Does git's builtin fsmonitor + untracked cache speed up the copy-index fingerprint on Windows?
usage: python -I fsmonitor_bench.py <work-root> <out.json> <files>"""
import json, os, sys, time
sys.argv = [sys.argv[0], sys.argv[1], sys.argv[2], "--sizes", sys.argv[3]]
src = open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "fingerprint.py"), encoding="utf-8").read()
src = src[:src.index("results = {")]  # reuse helpers only
exec(src)
n = SIZES[0]
repo, _ = make_big(n)
res = {"files": n}
def timed(label, f, reps=3):
    xs = []
    for _ in range(reps):
        t = time.perf_counter(); f(); xs.append((time.perf_counter() - t) * 1000)
    res[label] = round(sorted(xs)[len(xs) // 2])
timed("status_plain", lambda: git(repo, "status", "--porcelain"))
timed("fp_copyIndex_plain", lambda: fp(repo, "copy-index"))
git(repo, "config", "core.fsmonitor", "true"); git(repo, "config", "core.untrackedCache", "true")
git(repo, "status", "--porcelain"); git(repo, "status", "--porcelain")  # start daemon, warm caches into real index
timed("status_fsmonitor", lambda: git(repo, "status", "--porcelain"))
timed("fp_copyIndex_fsmonitor", lambda: fp(repo, "copy-index"))
for k in range(10): write(repo, f"src/m{k:03d}/p00/f{k}.cs", "// edit\n")
timed("fp_copyIndex_fsmonitor_10edits", lambda: fp(repo, "copy-index"))
res["treeStillCorrect"] = fp(repo, "copy-index")[0] == fp(repo, "read-tree")[0]
git(repo, "fsmonitor--daemon", "stop", check=False)
rmtree(repo)
json.dump(res, open(sys.argv[2], "w"), indent=2); print(json.dumps(res))
