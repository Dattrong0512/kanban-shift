"""Launch the published exe once and exercise /api/sqlite, /api/vec (twice) and the SignalR hub."""
import json, os, subprocess, sys, tempfile, time, urllib.request
exe, out = sys.argv[1], sys.argv[2]
PORT = 5231
data = tempfile.mkdtemp(prefix="ks-smoke-")
p = subprocess.Popen([exe, "--port", str(PORT), "--data", data], stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
print(p.stdout.readline().strip())
def get(path):
    t = time.perf_counter()
    with urllib.request.urlopen(f"http://127.0.0.1:{PORT}{path}", timeout=60) as r:
        body = r.read(); ct = r.headers.get("Content-Type")
    return body, ct, (time.perf_counter() - t) * 1000
res = {}
try:
    body, ct, ms = get("/"); res["index"] = {"contentType": ct, "bytes": len(body), "ms": ms, "hasRoot": b'id="root"' in body}
    asset = body.decode().split('src="')[1].split('"')[0]
    b2, ct2, ms2 = get(asset); res["asset"] = {"path": asset, "contentType": ct2, "bytes": len(b2), "ms": ms2}
    for name in ("info", "sqlite", "vec", "vec"):
        b, _, ms = get(f"/api/{name}"); d = json.loads(b); d["_httpMs"] = ms
        res.setdefault(name, []).append(d)
    node = subprocess.run(["node", "web/signalr-test.mjs", f"http://127.0.0.1:{PORT}/hubs/poc"], capture_output=True, text=True, encoding="utf-8", timeout=60)
    res["signalr"] = json.loads(node.stdout.strip().splitlines()[-1]) if node.returncode == 0 else {"error": node.stderr[-800:]}
finally:
    p.kill(); p.wait()
json.dump(res, open(out, "w", encoding="utf-8"), indent=2, ensure_ascii=False)
print("saved", out)
