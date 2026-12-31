"""Builds PairDeck (called DirectCast before 5.0; code names are unchanged). Usage: python build.py [apk] [exe]
Needs (env): JAVA_HOME (JDK 17), BT (Android build-tools dir), ANDROID_JAR (android.jar, API 36), ZXING (zxing core jar), DOTNET_ROOT (.NET 10 SDK).
Signing: SIGN_DIR must hold directcast.jks and password.txt. Keep that folder private and backed up."""
import os, subprocess, sys, shutil, pathlib
root = pathlib.Path(__file__).resolve().parent
out = pathlib.Path(os.environ.get('OUT', root / 'out')); out.mkdir(parents=True, exist_ok=True)
E = os.environ

def run(*a, **k):
    r = subprocess.run([str(x) for x in a], capture_output=True, text=True, **k)
    if r.returncode or 'error:' in r.stderr:
        sys.exit(f'{a[0]} failed\n{r.stdout[-6000:]}\n{r.stderr[-6000:]}')
    if r.stderr.strip(): print(r.stderr.strip()[-3000:])
    return r.stdout

def apk():
    pack('android', 'PairDeck-Android-v6.13.apk')

def pack(folder, name, more=()):
    java, bt = pathlib.Path(E['JAVA_HOME']) / 'bin', pathlib.Path(E['BT'])
    t = out / folder; shutil.rmtree(t, ignore_errors=True); (t / 'cls').mkdir(parents=True); (t / 'gen').mkdir(); (t / 'dex').mkdir()
    a = root / folder
    run(bt / 'aapt2.exe', 'compile', '--dir', a / 'res', '-o', t / 'res.zip')
    run(bt / 'aapt2.exe', 'link', '-I', E['ANDROID_JAR'], '--manifest', a / 'AndroidManifest.xml', '--java', t / 'gen', '-o', t / 'base.apk', t / 'res.zip')
    src = [*more, *a.glob('src/**/*.java'), *t.glob('gen/**/*.java')]
    run(java / 'javac.exe', '-Xlint:-options', '-source', '11', '-target', '11', '-encoding', 'UTF-8', '-classpath', os.pathsep.join([E['ANDROID_JAR'], E['ZXING']]), '-d', t / 'cls', *src)
    env = {**E, 'PATH': str(java) + os.pathsep + E['PATH']}
    # D8, not R8: R8 8.2 strips an enum method ZXing needs, which broke QR scanning in 5.1.0. D8 ships exactly the code the tests run.
    d8 = [java / 'java.exe', '-cp', bt / 'lib' / 'd8.jar']
    run(*d8, 'com.android.tools.r8.D8', '--release', '--min-api', '29', '--lib', E['ANDROID_JAR'], '--output', t / 'dex', *([E['ZXING']] if folder == 'android' else []), *t.glob('cls/**/*.class'), env=env)
    import zipfile
    with zipfile.ZipFile(t / 'base.apk', 'a', zipfile.ZIP_DEFLATED) as z:
        for d in (t / 'dex').glob('*.dex'): z.write(d, d.name)
    run(bt / 'zipalign.exe', '-f', '4', t / 'base.apk', t / 'aligned.apk')
    s = pathlib.Path(E['SIGN_DIR']); final = out / name
    run(java / 'java.exe', '-jar', bt / 'lib' / 'apksigner.jar', 'sign', '--ks', s / 'directcast.jks', '--ks-pass', f'file:{s / "password.txt"}', '--out', final, t / 'aligned.apk')
    print(final, final.stat().st_size)

def exe():
    p = out / 'exe'; shutil.rmtree(p, ignore_errors=True)
    run(pathlib.Path(E['DOTNET_ROOT']) / 'dotnet.exe', 'publish', root / 'windows', '-c', 'Release', '-o', p)
    f = p / 'PairDeck.exe'; shutil.copy(f, out / 'PairDeck-Windows-v6.13.exe'); print(f, f.stat().st_size, [x.name for x in p.iterdir()])

for step in sys.argv[1:] or ['apk', 'exe']: {'apk': apk, 'exe': exe}[step]()
