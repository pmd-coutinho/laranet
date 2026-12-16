# M10 benchmark: edit-to-refresh timing under dotnet watch for BOTH view engines, the protocol of
# ../m10-blade/dev-loop.md. Run against a scratch COPY of LaraNet.PoC: it edits files there.
#   python3 dev-loop-timing.py <copy>/LaraNet.PoC blade|razor
# blade: src/PoC.App (Debug, in-memory, no database), the home page view Views/pages/home.blade.html.
# razor: benchmarks/RazorPages.Baseline (Debug, no database), the home page Pages/Index.cshtml.
# Both first get the same home page model, HomePage(string Tagline), with the markers 'template-v0' in the template
# and 'model-v0' in C#. Then: three template text edits, three C# value edits, two model shape edits (a new record
# property used by the template). Each time is from the file write to the first GET / with the change (50 ms polling).
import subprocess, time, urllib.request, os, sys, signal
root, engine = sys.argv[1], sys.argv[2]
port = 18200 if engine == 'blade' else 18201
if engine == 'blade':
    app = os.path.join(root, 'src/PoC.App')
    template, code, models = 'Views/pages/home.blade.html', 'App/Http/Controllers/Web/HomeController.cs', 'App/Http/Views/ViewModels.cs'
    use = lambda name: '{{ Model.%s }}' % name
else:
    app = os.path.join(root, 'benchmarks/RazorPages.Baseline')
    template, code, models = 'Pages/Index.cshtml', 'Pages/PageModels.cs', 'Pages/PageModels.cs'
    use = lambda name: '@Model.Home.%s' % name

def edit(path, old, new):
    p = os.path.join(app, path); s = open(p).read(); assert old in s, (path, old); open(p, 'w').write(s.replace(old, new, 1))

def append(path, text):
    with open(os.path.join(app, path), 'a') as f: f.write(text)

# The home page model and markers (the same starting point for both engines).
if engine == 'blade':
    edit(template, "@extends('layouts.app')", "@model(HomePage)\n@use(PoC.App.App.Http.Views)\n@extends('layouts.app')")
    edit(template, '<p><a href=', '<p class="tagline">template-v0 ' + use('Tagline') + '</p>\n<p><a href=')
    edit(code, 'public Response Index(Request request) => Views_Pages_Home.Render(request);',
         'public Response Index(Request request) => Views_Pages_Home.Render(request, new HomePage("model-v0"));')
    append(models, '\npublic sealed record HomePage(string Tagline);\n')
else:
    edit(template, '@page "/"', '@page "/"\n@model HomeModel')
    edit(template, '<p><a href=', '<p class="tagline">template-v0 ' + use('Tagline') + '</p>\n<p><a href=')
    append(code, '\npublic sealed record HomePage(string Tagline);\n\npublic sealed class HomeModel : PageModel\n{\n'
                 '    public HomePage Home { get; private set; } = null!;\n\n'
                 '    public void OnGet() => Home = new HomePage("model-v0");\n}\n')

env = dict(os.environ, DOTNET_WATCH_RESTART_ON_RUDE_EDIT='1', DOTNET_WATCH_SUPPRESS_EMOJIS='1', DOTNET_CLI_TELEMETRY_OPTOUT='1')
env.pop('LARANET_CONNECTION_STRING', None)
log = open(os.path.join(os.path.dirname(root), f'watch-{engine}.log'), 'w')
proc = subprocess.Popen(['dotnet', 'watch', '--non-interactive', 'run', '--', '--port', str(port)], cwd=app, env=env,
                        stdout=log, stderr=subprocess.STDOUT, start_new_session=True)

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

def report(label, r): print(f'{engine} {label}: {r:.2f}s' if r is not None else f'{engine} {label}: timeout', flush=True)

try:
    t = wait(lambda b: 'template-v0' in b, 300); report('startup', t)
    time.sleep(3)
    for i in range(1, 4):
        edit(template, f'template-v{i-1}', f'template-v{i}')
        report(f'template edit {i}', wait(lambda b, i=i: f'template-v{i}' in b)); time.sleep(3)
    for i in range(1, 4):
        edit(code, f'model-v{i-1}', f'model-v{i}')
        report(f'C# value edit {i}', wait(lambda b, i=i: f'model-v{i}' in b)); time.sleep(3)
    for i in range(1, 3):
        edit(models, 'public sealed record HomePage(string Tagline', f'public sealed record HomePage(string Tagline, int Extra{i} = {i}0')
        edit(template, '<p class="tagline">', f'<p class="extra">extra-{use(f"Extra{i}")}</p><p class="tagline">')
        report(f'model property + template edit {i}', wait(lambda b, i=i: f'extra-{i}0' in b)); time.sleep(3)
finally:
    os.killpg(proc.pid, signal.SIGTERM)
    try: proc.wait(20)
    except subprocess.TimeoutExpired: os.killpg(proc.pid, signal.SIGKILL); proc.wait()
