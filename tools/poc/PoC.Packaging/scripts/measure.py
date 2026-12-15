"""Measure startup time, idle memory and bundle extraction for each published variant.

usage: python measure.py <out-dir> <results.json> [warm_runs]
Cold run = fresh DOTNET_BUNDLE_EXTRACT_BASE_DIR + fresh data dir (first launch on a machine).
Warm run = same extract dir (natives already extracted).
"""
import json, os, shutil, subprocess, sys, tempfile, time, urllib.request

out_dir, results_path = sys.argv[1], sys.argv[2]
warm_runs = int(sys.argv[3]) if len(sys.argv) > 3 else 5
PORT = 5231

def get(path, timeout=2):
    with urllib.request.urlopen(f"http://127.0.0.1:{PORT}{path}", timeout=timeout) as r:
        return json.loads(r.read())

def run_once(exe, extract_dir, data_dir, idle_s=0):
    env = dict(os.environ, DOTNET_BUNDLE_EXTRACT_BASE_DIR=extract_dir)
    t0 = time.perf_counter()
    p = subprocess.Popen([exe, "--port", str(PORT), "--data", data_dir], env=env,
                         stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    ready_ms = None
    line = p.stdout.readline()
    if line.startswith("READY"):
        ready_ms = (time.perf_counter() - t0) * 1000
    info, first_ok_ms = None, None
    while time.perf_counter() - t0 < 30:
        try:
            info = get("/api/info"); first_ok_ms = (time.perf_counter() - t0) * 1000; break
        except Exception:
            time.sleep(0.01)
    idle = None
    if idle_s:
        time.sleep(idle_s); idle = get("/api/info")
    p.kill(); p.wait()
    return {"readyMs": ready_ms, "firstHttpOkMs": first_ok_ms, "selfReportedStartupMs": info and info["startupMs"],
            "workingSetMbAtStart": info and info["workingSetMb"],
            "idle": idle and {k: idle[k] for k in ("workingSetMb", "privateMb", "gcHeapMb", "threads")}}

results = {}
for variant in sorted(os.listdir(out_dir)):
    exe = os.path.join(out_dir, variant, "kanban-shift-poc.exe")
    if not os.path.exists(exe): continue
    root = tempfile.mkdtemp(prefix=f"ks-pkg-{variant}-")
    extract, data = os.path.join(root, "extract"), os.path.join(root, "data")
    cold = run_once(exe, extract, data, idle_s=10)
    extracted = []
    for d, _, files in os.walk(extract):
        for f in files:
            fp = os.path.join(d, f); extracted.append({"file": os.path.relpath(fp, extract).replace("\\", "/"), "bytes": os.path.getsize(fp)})
    warm = [run_once(exe, extract, data) for _ in range(warm_runs)]
    ws = sorted(w["firstHttpOkMs"] for w in warm)
    results[variant] = {"exeBytes": os.path.getsize(exe), "cold": cold, "warmFirstHttpOkMs": ws,
                        "warmMedianMs": ws[len(ws) // 2], "extractedFiles": extracted}
    print(variant, json.dumps({k: results[variant][k] for k in ("exeBytes", "warmMedianMs")}), "cold", round(cold["firstHttpOkMs"]), "idle", cold["idle"])
    shutil.rmtree(root, ignore_errors=True)

json.dump(results, open(results_path, "w", encoding="utf-8"), indent=2)
