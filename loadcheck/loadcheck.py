"""
Load check: can the Roslyn Analyzer API open each SWE-Sharp-Bench repository cleanly?

For one task per repository (the newest one whose fix touches non-test C# code):
  1. clone the repo (once) and check out the task's base_commit (+ submodules)
  2. pick the solution that contains the file the real fix changes
  3. start a fresh API process, POST /reload with restore, and wait for the load
  4. record /health (status, projects, documents, workspace diagnostics, warnings),
     load time and peak memory (API + Roslyn BuildHost processes)
  5. spot-check /file on the files the real fix changes: are calls resolved, and does the
     file have compiler errors (which would mean missing references, not bad code —
     the code at base_commit builds in the benchmark's own environment)

Results are appended to results/loadcheck.jsonl (one line per repo; re-running skips repos
already done unless --force) and summarized in results/summary.md.

Usage:
  python loadcheck.py                      # all 17 repos
  python loadcheck.py --repos Polly serilog
  python loadcheck.py --force --repos Avalonia
"""
import argparse
import collections
import csv
import json
import os
import re
import socket
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.request

import psutil

HERE = os.path.dirname(os.path.abspath(__file__))
API_ROOT = os.path.dirname(HERE)
API_DLL = os.path.join(API_ROOT, "bin", "Debug", "net8.0", "RoslynAnalyzerApi.dll")
BENCH_CSV = r"C:\Users\jtava\prose\misc\SWE-Sharp-Bench\data\benchmark\swe-sharp-bench.csv"
DEFAULT_REPOS_DIR = r"C:\Users\jtava\swe-sharp-repos"
RESULTS_DIR = os.path.join(HERE, "results")
RESULTS_FILE = os.path.join(RESULTS_DIR, "loadcheck.jsonl")
SUMMARY_FILE = os.path.join(RESULTS_DIR, "summary.md")

LOAD_TIMEOUT_S = 60 * 60
MAX_SPOT_FILES = 3

# Per-repo environment setup, mirroring the benchmark harness's pre_install/install steps where
# they matter for *loading* (harness: swe_sharp_bench/constants.py). Run after checkout + clean.
DOTNET_FLAGS = ["-p:NuGetAudit=false", "-nodeReuse:false"]
REPO_SETUP = {
    "AvaloniaUI/Avalonia": {
        # The full solution needs android/wasm/Tizen workloads (the harness installs them on Linux);
        # the repo's own desktop filter covers the projects the benchmark's tests exercise.
        "solution": "Avalonia.Desktop.slnf",
        # Avalonia's projects run GenerateAvaloniaResources (BeforeTargets=CoreCompile) through
        # TaskFactory="TaskHostFactory" from the repo's own build output. Inside Roslyn's design-time
        # build the task host never starts and loading hangs. The target is incremental, so building
        # once (as the harness's install step does) leaves it up to date and design-time skips it.
        "prepare": [["dotnet", "build", "Avalonia.Desktop.slnf", "-c", "Debug", *DOTNET_FLAGS]],
    },
}


def log(msg):
    print(time.strftime("%H:%M:%S"), msg, flush=True)


# ---- task selection -------------------------------------------------------------------------

def is_test_path(path):
    return "test" in path.lower()


def changed_source_files(patch):
    files = [line[6:] for line in patch.splitlines() if line.startswith("+++ b/")]
    return [f for f in files if f.endswith(".cs") and not is_test_path(f)]


def pick_instances():
    csv.field_size_limit(10 ** 9)
    with open(BENCH_CSV, encoding="utf8") as f:
        rows = list(csv.DictReader(f))
    by_repo = collections.defaultdict(list)
    for row in rows:
        if changed_source_files(row["patch"]):
            by_repo[row["repo"]].append(row)
    picked = [max(rs, key=lambda r: r["created_at"]) for rs in by_repo.values()]
    missing = {r["repo"] for r in rows} - set(by_repo)
    if missing:
        log(f"WARNING: no task with non-test .cs changes for {sorted(missing)}")
    return sorted(picked, key=lambda r: r["repo"].lower())


# ---- git ------------------------------------------------------------------------------------

def git(args, cwd, timeout=3600):
    result = subprocess.run(["git", "-c", "core.longpaths=true", *args], cwd=cwd,
                            capture_output=True, text=True, timeout=timeout)
    if result.returncode != 0:
        raise RuntimeError(f"git {' '.join(args)} failed: {result.stderr.strip()[-800:]}")
    return result.stdout


def prepare_repo(task, repos_dir):
    owner, name = task["repo"].split("/")
    repo_dir = os.path.join(repos_dir, f"{owner}__{name}")
    # Full clones: Nerdbank.GitVersioning (MessagePack, StackExchange.Redis) reads git history via
    # libgit2, which can't handle partial (blob:none) or shallow clones — the project then fails to load.
    if not os.path.isdir(os.path.join(repo_dir, ".git")):
        log(f"  cloning {task['repo']}")
        os.makedirs(repos_dir, exist_ok=True)
        git(["clone", f"https://github.com/{task['repo']}.git", repo_dir], cwd=repos_dir)
    elif subprocess.run(["git", "config", "remote.origin.partialclonefilter"], cwd=repo_dir,
                        capture_output=True, text=True).stdout.strip():
        log("  converting partial clone to full (git fetch --refetch)")
        git(["config", "--unset", "remote.origin.partialclonefilter"], cwd=repo_dir)
        git(["config", "remote.origin.promisor", "false"], cwd=repo_dir)
        git(["fetch", "--refetch", "origin"], cwd=repo_dir)
    # A partial clone leaves core.repositoryformatversion=1, which older libgit2-based tools
    # (SourceLink's Microsoft.Build.Tasks.Git 1.1.x: "Unsupported repository version 1") reject.
    # Version 0 is correct whenever no git extensions are configured.
    has_extensions = subprocess.run(["git", "config", "--get-regexp", r"^extensions\."], cwd=repo_dir,
                                    capture_output=True, text=True).stdout.strip()
    if not has_extensions:
        git(["config", "core.repositoryformatversion", "0"], cwd=repo_dir)
    base = task["base_commit"]
    try:
        git(["cat-file", "-e", f"{base}^{{commit}}"], cwd=repo_dir)
    except RuntimeError:
        log(f"  fetching {base[:12]} (not on a fetched branch)")
        git(["fetch", "origin", base], cwd=repo_dir)
    log(f"  checkout {base[:12]} + clean")
    git(["checkout", "-f", "--detach", base], cwd=repo_dir)
    git(["clean", "-ffdx"], cwd=repo_dir)
    if os.path.exists(os.path.join(repo_dir, ".gitmodules")):
        log("  submodules")
        git(["submodule", "update", "--init", "--recursive", "--force"], cwd=repo_dir)
    return repo_dir


# ---- solution selection ---------------------------------------------------------------------

PROJECT_LINE = re.compile(r'^Project\("[^"]*"\)\s*=\s*"[^"]*",\s*"([^"]+\.csproj)"', re.M)


def solution_projects(sln_path):
    with open(sln_path, encoding="utf-8-sig", errors="replace") as f:
        text = f.read()
    base = os.path.dirname(sln_path)
    return [os.path.normpath(os.path.join(base, p.replace("\\", os.sep))) for p in PROJECT_LINE.findall(text)]


def find_solution(repo_dir, repo_name, target_files):
    candidates = []
    for root, dirs, files in os.walk(repo_dir):
        dirs[:] = [d for d in dirs if not d.startswith(".") and d not in ("bin", "obj", "node_modules")]
        if os.path.relpath(root, repo_dir).count(os.sep) >= 2:
            dirs[:] = []
        candidates += [os.path.join(root, f) for f in files if f.endswith(".sln")]
    if not candidates:
        return None, []

    targets = [os.path.normpath(os.path.join(repo_dir, t)) for t in target_files]
    short = repo_name.split("/")[1].lower().replace("-", "").replace(".", "")

    def score(sln):
        projects = solution_projects(sln)
        dirs = [os.path.dirname(p) + os.sep for p in projects]
        owns_target = any(t.startswith(d) for t in targets for d in dirs)
        name_match = short in os.path.basename(sln).lower().replace("-", "").replace(".", "")
        return (owns_target, name_match, len(projects))

    ranked = sorted(candidates, key=score, reverse=True)
    return ranked[0], [os.path.relpath(c, repo_dir) for c in candidates]


def global_json_sdk(repo_dir):
    path = os.path.join(repo_dir, "global.json")
    if not os.path.exists(path):
        return None
    try:
        with open(path, encoding="utf-8-sig") as f:
            sdk = json.load(f).get("sdk", {})
        return f"{sdk.get('version')} (rollForward={sdk.get('rollForward', 'default')})"
    except (ValueError, OSError) as ex:
        return f"unreadable: {ex}"


# ---- API process ----------------------------------------------------------------------------

def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def http(method, url, body=None, timeout=60):
    data = None if body is None else json.dumps(body).encode()
    req = urllib.request.Request(url, data=data, method=method, headers={"Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            return resp.status, json.loads(resp.read() or b"null")
    except urllib.error.HTTPError as ex:
        return ex.code, json.loads(ex.read() or b"null")


class ApiProcess:
    def __init__(self):
        self.port = free_port()
        self.base = f"http://127.0.0.1:{self.port}/api/Analyze"
        self.log_path = os.path.join(RESULTS_DIR, "api-last-run.log")
        self._log = open(self.log_path, "w", encoding="utf8")
        self.proc = subprocess.Popen(
            ["dotnet", API_DLL, "--urls", f"http://127.0.0.1:{self.port}", "--Roslyn:CallLogPath="],
            cwd=os.path.dirname(API_DLL), stdout=self._log, stderr=subprocess.STDOUT)
        self.peak_mb = 0.0
        self._stop = threading.Event()
        self._sampler = threading.Thread(target=self._sample, daemon=True)
        deadline = time.time() + 60
        while time.time() < deadline:
            try:
                http("GET", self.base + "/health", timeout=2)
                break
            except (urllib.error.URLError, ConnectionError, socket.timeout):
                if self.proc.poll() is not None:
                    raise RuntimeError(f"API exited with {self.proc.returncode}; see {self.log_path}")
                time.sleep(0.3)
        else:
            raise RuntimeError("API did not start within 60s")
        self._sampler.start()

    def _sample(self):
        # Peak resident memory of the API plus its children (Roslyn BuildHost, dotnet restore).
        try:
            root = psutil.Process(self.proc.pid)
        except psutil.NoSuchProcess:
            return
        while not self._stop.wait(0.5):
            try:
                procs = [root] + root.children(recursive=True)
                total = 0
                for p in procs:
                    try:
                        total += p.memory_info().rss
                    except psutil.NoSuchProcess:
                        pass
                self.peak_mb = max(self.peak_mb, total / 2 ** 20)
            except psutil.NoSuchProcess:
                return

    def stop(self):
        self._stop.set()
        try:
            for child in psutil.Process(self.proc.pid).children(recursive=True):
                child.kill()
        except psutil.NoSuchProcess:
            pass
        self.proc.kill()
        self.proc.wait()
        self._log.close()


# ---- the check ------------------------------------------------------------------------------

def spot_check(api, repo_dir, files):
    results = []
    for rel in files[:MAX_SPOT_FILES]:
        if not os.path.exists(os.path.join(repo_dir, rel)):
            results.append({"file": rel, "error": "not present at base_commit (new file in fix)"})
            continue
        started = time.time()
        status, body = http("POST", api.base + "/file", {"filePath": rel}, timeout=600)
        entry = {"file": rel, "http": status, "ms": int((time.time() - started) * 1000)}
        if status == 200:
            calls = [c for m in body["methods"] for c in m["calls"]]
            unresolved = [c for c in calls if c.endswith("(unresolved)")]
            errors = [d for d in (body.get("diagnostics") or []) if d["severity"] == "Error"]
            entry.update({
                "project": body.get("project"),
                "methods": len(body["methods"]),
                "calls": len(calls),
                "unresolved": len(unresolved),
                "unresolvedSample": unresolved[:5],
                "errors": len(errors),
                "errorIds": dict(collections.Counter(d["id"] for d in errors)),
                "errorSample": [f"{d['id']} L{d['line']}: {d['message'][:140]}" for d in errors[:3]],
            })
        else:
            entry["body"] = body
        results.append(entry)
    return results


def verdict(result):
    health = result.get("health") or {}
    if result.get("error") or health.get("status") != "ready":
        return "FAIL"
    spots = [s for s in result.get("spotCheck", []) if "calls" in s]
    problems = (health.get("workspaceDiagnosticCount", 0) or health.get("warnings")
                or any(s["unresolved"] or s["errors"] for s in spots) or not spots)
    return "PARTIAL" if problems else "OK"


def check(task, repos_dir):
    result = {"repo": task["repo"], "instance": task["instance_id"], "baseCommit": task["base_commit"],
              "targetFiles": changed_source_files(task["patch"])}
    started = time.time()
    api = None
    try:
        t0 = time.time()
        repo_dir = prepare_repo(task, repos_dir)
        result["prepareSeconds"] = round(time.time() - t0, 1)
        result["globalJsonSdk"] = global_json_sdk(repo_dir)

        setup = REPO_SETUP.get(task["repo"], {})
        for cmd in setup.get("prepare", []):
            log(f"  prepare: {' '.join(cmd)}")
            t0 = time.time()
            proc = subprocess.run(cmd, cwd=repo_dir, capture_output=True, text=True, timeout=3600)
            result.setdefault("prepare", []).append({
                "cmd": " ".join(cmd), "exit": proc.returncode, "seconds": round(time.time() - t0, 1),
                "tail": (proc.stdout + proc.stderr)[-1500:] if proc.returncode else None})
            if proc.returncode:
                log(f"  prepare FAILED ({proc.returncode})")

        sln, candidates = find_solution(repo_dir, task["repo"], result["targetFiles"])
        result["solutionCandidates"] = candidates
        if "solution" in setup:
            sln = os.path.join(repo_dir, setup["solution"])
        if sln is None:
            raise RuntimeError("no .sln found within 2 directory levels")
        result["solution"] = os.path.relpath(sln, repo_dir)
        log(f"  solution {result['solution']} (of {len(candidates)}), global.json sdk {result['globalJsonSdk']}")

        api = ApiProcess()
        log("  loading (restore + MSBuildWorkspace)…")
        t0 = time.time()
        status, reload = http("POST", api.base + "/reload", {"path": sln, "restore": True}, timeout=LOAD_TIMEOUT_S)
        result["loadSeconds"] = round(time.time() - t0, 1)
        _, health = http("GET", api.base + "/health")
        result["health"] = {
            "status": health["status"],
            "projects": health["projectCount"],
            "documents": health["documentCount"],
            "workspaceDiagnosticCount": health["workspaceDiagnosticCount"],
            "workspaceDiagnostics": [f"{d['kind']}: {d['message'][:300]}" for d in health["workspaceDiagnostics"][:8]],
            "warnings": health["warnings"][:8],
            "skippedProjects": [s[:200] for s in health.get("skippedProjects", [])],
            "error": health.get("error"),
        }
        log(f"  {health['status']} in {result['loadSeconds']}s: {health['projectCount']} projects, "
            f"{health['documentCount']} docs, {health['workspaceDiagnosticCount']} workspace diagnostics, "
            f"{len(health['warnings'])} warnings")
        if health["status"] == "ready":
            result["spotCheck"] = spot_check(api, repo_dir, result["targetFiles"])
        result["peakMemoryMB"] = round(api.peak_mb)
    except Exception as ex:  # record and move on to the next repo
        result["error"] = f"{type(ex).__name__}: {ex}"
        log(f"  ERROR {result['error'][:300]}")
    finally:
        if api is not None:
            result.setdefault("peakMemoryMB", round(api.peak_mb))
            api.stop()
    result["totalSeconds"] = round(time.time() - started, 1)
    result["verdict"] = verdict(result)
    return result


def write_summary(results):
    lines = [
        "# Load check results", "",
        "| Repo | Verdict | Load (s) | Peak MB | Projects | Docs | Workspace diag | Spot check (unresolved calls / errors) | global.json SDK |",
        "|---|---|---|---|---|---|---|---|---|",
    ]
    for r in sorted(results, key=lambda r: r["repo"].lower()):
        h = r.get("health") or {}
        spots = "; ".join(
            f"{os.path.basename(s['file'])}: {s['unresolved']}/{s['calls']} unresolved, {s['errors']} err"
            if "calls" in s else f"{os.path.basename(s['file'])}: {s.get('error') or s.get('http')}"
            for s in r.get("spotCheck", []))
        lines.append(
            f"| {r['repo']} | {r['verdict']} | {r.get('loadSeconds', '')} | {r.get('peakMemoryMB', '')} | "
            f"{h.get('projects', '')} | {h.get('documents', '')} | {h.get('workspaceDiagnosticCount', '')} | "
            f"{spots or r.get('error', '')[:120]} | {r.get('globalJsonSdk') or ''} |")
    with open(SUMMARY_FILE, "w", encoding="utf8") as f:
        f.write("\n".join(lines) + "\n")


def main():
    global BENCH_CSV, RESULTS_DIR, RESULTS_FILE, SUMMARY_FILE, API_DLL
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--repos", nargs="*", help="substring filter on repo names")
    parser.add_argument("--repos-dir", default=DEFAULT_REPOS_DIR)
    parser.add_argument("--force", action="store_true", help="re-run repos that already have results")
    parser.add_argument("--bench-csv", default=BENCH_CSV, help="SWE-Sharp-Bench dataset CSV")
    parser.add_argument("--results-dir", default=RESULTS_DIR, help="where loadcheck.jsonl and summary.md go")
    parser.add_argument("--api-dll", default=API_DLL, help="built RoslynAnalyzerApi.dll to run")
    args = parser.parse_args()

    BENCH_CSV, API_DLL = args.bench_csv, os.path.abspath(args.api_dll)
    RESULTS_DIR = os.path.abspath(args.results_dir)
    RESULTS_FILE = os.path.join(RESULTS_DIR, "loadcheck.jsonl")
    SUMMARY_FILE = os.path.join(RESULTS_DIR, "summary.md")

    if not os.path.exists(API_DLL):
        sys.exit(f"API not built: {API_DLL} (run `dotnet build` in {API_ROOT})")
    os.makedirs(RESULTS_DIR, exist_ok=True)

    existing = {}
    if os.path.exists(RESULTS_FILE):
        with open(RESULTS_FILE, encoding="utf8") as f:
            for line in f:
                r = json.loads(line)
                existing[r["repo"]] = r

    tasks = pick_instances()
    if args.repos:
        tasks = [t for t in tasks if any(f.lower() in t["repo"].lower() for f in args.repos)]

    for i, task in enumerate(tasks, 1):
        if task["repo"] in existing and not args.force:
            log(f"[{i}/{len(tasks)}] {task['repo']}: already done ({existing[task['repo']]['verdict']}), skipping")
            continue
        log(f"[{i}/{len(tasks)}] {task['repo']} — {task['instance_id']}")
        result = check(task, args.repos_dir)
        log(f"  => {result['verdict']} ({result['totalSeconds']}s, peak {result.get('peakMemoryMB')} MB)")
        existing[task["repo"]] = result
        with open(RESULTS_FILE, "w", encoding="utf8") as f:
            for r in existing.values():
                f.write(json.dumps(r) + "\n")
        write_summary(existing.values())

    write_summary(existing.values())
    log(f"done — summary: {SUMMARY_FILE}")


if __name__ == "__main__":
    main()
