# M10 benchmark: where a template mistake is reported, Blade (PoC.App) against Razor Pages (RazorPages.Baseline).
# Run against a scratch COPY of LaraNet.PoC: it edits files there and restores each one afterwards.
#   python3 build-errors.py <copy>/LaraNet.PoC
# Three mistakes per engine: a misspelt model member, a misspelt component/partial, a misspelt route/page name. Each
# is built (Debug); when the build passes, the app is started without a database and GET / shows what a browser gets.
import subprocess, os, sys, re, time, urllib.request, urllib.error, signal
root = os.path.abspath(sys.argv[1])
cases = [
    ('blade', 'model member', 'src/PoC.App', 'Views/pages/posts/index.blade.html', '{{ post.Title }}', '{{ post.Titel }}', None),
    ('razor', 'model member', 'benchmarks/RazorPages.Baseline', 'Pages/Posts/Index.cshtml', '@post.Title', '@post.Titel', None),
    ('blade', 'component name', 'src/PoC.App', 'Views/pages/home.blade.html', '<p><a href=', '<x-feild name="note" label="Note" />\n<p><a href=', '/'),
    ('razor', 'partial name', 'benchmarks/RazorPages.Baseline', 'Pages/Index.cshtml', '<p><a href=', '@await Html.PartialAsync("_Feild", new FieldModel("note", "Note"))\n<p><a href=', '/'),
    ('blade', 'route name', 'src/PoC.App', 'Views/pages/home.blade.html', 'route("uploads.create")', 'route("uploads.creat")', '/'),
    ('razor', 'page name', 'benchmarks/RazorPages.Baseline', 'Pages/Index.cshtml', 'Url.Page("/Uploads")', 'Url.Page("/Upload")', '/'),
]
env = dict(os.environ, DOTNET_CLI_TELEMETRY_OPTOUT='1'); env.pop('LARANET_CONNECTION_STRING', None)
clean = lambda s: s.replace(root, '<copy>')
for engine, mistake, project, path, old, new, url in cases:
    full = os.path.join(root, project, path); original = open(full).read(); assert old in original, (path, old)
    open(full, 'w').write(original.replace(old, new, 1))
    try:
        build = subprocess.run(['dotnet', 'build', '-c', 'Debug', '--nologo', '-clp:NoSummary'], cwd=os.path.join(root, project),
                               env=env, capture_output=True, text=True)
        errors = sorted({clean(l.strip().split(' [')[0]) for l in build.stdout.splitlines() if ': error ' in l})
        print(f'## {engine}: misspelt {mistake} ({path}: `{old}` -> `{new.splitlines()[0]}`)\n')
        print(f'Build: {"failed" if build.returncode else "passed"}.\n')
        for e in errors: print(f'    {e}')
        if not build.returncode and url:
            dll = 'PoC.App.dll' if engine == 'blade' else 'RazorPages.Baseline.dll'
            app = subprocess.Popen(['dotnet', os.path.join(root, project, 'bin/Debug/net10.0', dll), '--port', '18210'], env=env,
                                   stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, text=True, start_new_session=True)
            try:
                for _ in range(100):
                    try:
                        with urllib.request.urlopen(f'http://127.0.0.1:18210{url}', timeout=2) as r: status, body = r.status, r.read().decode()
                        break
                    except urllib.error.HTTPError as e: status, body = e.code, e.read().decode(); break
                    except Exception: time.sleep(0.1)
                snippet = [l for l in body.splitlines() if 'Upload' in l or 'feild' in l.lower() or 'error' in l.lower()][:3]
                print(f'\nRun: GET {url} -> {status}.')
                for l in snippet: print(f'    {l.strip()}')
            finally:
                os.killpg(app.pid, signal.SIGTERM); app.wait(10)
        print()
    finally:
        open(full, 'w').write(original)
