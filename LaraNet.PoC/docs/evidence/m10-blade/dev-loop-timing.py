# M10 phase 2: edit-to-refresh timing under dotnet watch (see dev-loop.md). Run against a COPY of LaraNet.PoC whose
# home page has a model (HomePage(string Tagline)) and the markers 'template-v0' and 'model-v0': it edits files.
# Usage: python3 dev-loop-timing.py <copy>/LaraNet.PoC
import subprocess, time, urllib.request, os, re, sys, signal
root = sys.argv[1]; app = os.path.join(root, 'src/PoC.App'); port = 18200
env = dict(os.environ, DOTNET_WATCH_RESTART_ON_RUDE_EDIT='1', DOTNET_WATCH_SUPPRESS_EMOJIS='1', DOTNET_CLI_TELEMETRY_OPTOUT='1')
log = open(os.path.join(os.path.dirname(root), 'watch.log'), 'w')
proc = subprocess.Popen(['dotnet', 'watch', '--non-interactive', 'run', '--', '--port', str(port)], cwd=app, env=env, stdout=log, stderr=subprocess.STDOUT, start_new_session=True)
def get():
    try:
        with urllib.request.urlopen(f'http://127.0.0.1:{port}/', timeout=2) as r: return r.read().decode()
    except Exception: return None
def wait(pred, limit=60):
    t = time.monotonic()
    while time.monotonic() - t < limit:
        body = get()
        if body and pred(body): return time.monotonic() - t
        time.sleep(0.05)
    return None
try:
    t = wait(lambda b: 'template-v0' in b, 300); print(f'startup {t:.1f}s', flush=True)
    time.sleep(3)
    def edit(path, old, new):
        p = os.path.join(app, path); s = open(p).read(); assert old in s, old; open(p, 'w').write(s.replace(old, new))
    for i in range(1, 4):
        edit('Views/pages/home.blade.html', f'template-v{i-1}', f'template-v{i}')
        t0 = time.monotonic(); r = wait(lambda b, i=i: f'template-v{i}' in b)
        print(f'template edit {i}: {r:.2f}s' if r else f'template edit {i}: timeout', flush=True); time.sleep(3)
    for i in range(1, 4):
        edit('App/Http/Controllers/Web/HomeController.cs', f'model-v{i-1}', f'model-v{i}')
        r = wait(lambda b, i=i: f'model-v{i}' in b)
        print(f'C# value edit {i}: {r:.2f}s' if r else f'C# value edit {i}: timeout', flush=True); time.sleep(3)
    # A model shape change: a new property on the record, used by the template (two files).
    for i in range(1, 3):
        edit('App/Http/Views/ViewModels.cs', 'public sealed record HomePage(string Tagline', f'public sealed record HomePage(string Tagline, int Extra{i} = {i}0')
        edit('Views/pages/home.blade.html', '<p class="tagline">', f'<p class="extra">extra-{{{{ Model.Extra{i} }}}}</p><p class="tagline">')
        r = wait(lambda b, i=i: f'extra-{i}0' in b)
        print(f'model property + template edit {i}: {r:.2f}s' if r else f'model shape edit {i}: timeout', flush=True); time.sleep(3)
finally:
    os.killpg(proc.pid, signal.SIGTERM); proc.wait(20)
