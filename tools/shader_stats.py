"""Compiled-kernel statistics of the weather player's field compute shaders (S0 FS6 step 0).

Compiles one kernel of one or more .compute files with the Windows SDK fxc (cs_5_0, /O3, the D3D11 target the player uses) and
reports dcl_temps (temporary registers), the instruction-slot estimate fxc prints, and counts of texture and indexed-constant
instructions in the disassembly. With --log it appends one Markdown row per shader to a file, so every change gets one row.

Usage:
  python tools/shader_stats.py --label "FS6 after (1)" [--kernel March] [--log .local/work/s0/FS6-SHADER-STATS.md] [name=path ...]
Default shaders: fs3 (frozen FS3 compute) and product (Assets/Linked/Resources/ReDefinitionAtmospheresFieldMarch.compute). Paths are
relative to tests/WeatherPlayer (the include root the player uses).
"""
import argparse
import datetime
import glob
import os
import re
import subprocess
import sys
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
PLAYER = os.path.join(ROOT, 'tests', 'WeatherPlayer')
OUT = os.path.join(ROOT, 'build', 'shader-stats')
DEFAULTS = {
    'fs3': 'Assets/Runner/FS3Resources/Resources/ReDefinitionFS3FieldMarch.compute',
    'product': 'Assets/Linked/Resources/ReDefinitionAtmospheresFieldMarch.compute',
}
TEX = re.compile(r'^\s*(sample\w*|ld\w*|gather\w*|resinfo\w*)\b', re.M)
CB_INDEXED = re.compile(r'cb\d+\[r\d+\.\w')


def find_fxc():
    """The newest x64 fxc of the installed Windows SDKs."""
    hits = sorted(glob.glob(r'C:\Program Files (x86)\Windows Kits\10\bin\*\x64\fxc.exe'))
    if not hits:
        raise SystemExit('fxc.exe not found (Windows SDK)')
    return hits[-1]


def stats(fxc, name, rel, kernel):
    """Compile one kernel; return a dict with temps, slots, texture and indexed-cbuffer counts and the compile seconds."""
    os.makedirs(OUT, exist_ok=True)
    asm = os.path.join(OUT, '%s_%s.asm' % (name, kernel))
    # the kernel's own "#pragma kernel NAME DEFINES" keywords, as Unity compiles it (S0 P06: MarchNet needs FS_NET; none for March)
    text = open(os.path.join(PLAYER, rel), encoding='utf-8', errors='replace').read()
    defines = []
    for k, keywords in KERNEL_PRAGMA.findall(text):
        if k == kernel:
            for keyword in keywords.split():
                defines += ['/D', keyword + '=1']
    t0 = time.time()
    run = subprocess.run([fxc, '/nologo', '/T', 'cs_5_0', '/E', kernel, '/O3', '/I', '.', '/D', 'SHADER_API_D3D11=1'] + defines + ['/Fc', asm, rel],
                         cwd=PLAYER, capture_output=True, text=True)
    seconds = time.time() - t0
    if run.returncode != 0:
        errors = [line for line in (run.stdout + run.stderr).splitlines() if 'error' in line]
        raise SystemExit('%s: fxc failed\n%s' % (name, '\n'.join(errors[:10])))
    text = open(asm, encoding='utf-8', errors='replace').read()
    temps = re.search(r'dcl_temps (\d+)', text)
    slots = re.search(r'Approximately (\d+) instruction slots', text)
    return {
        'name': name, 'path': rel, 'kernel': kernel,
        'temps': int(temps.group(1)) if temps else -1,
        'slots': int(slots.group(1)) if slots else -1,
        'tex': len(TEX.findall(text)),
        'cb_indexed': len(CB_INDEXED.findall(text)),
        'fxc_s': seconds,
    }


# keywords on the pragma's own line only ([ \t], not \s: a blank line and "Texture2DArray<...>" after "#pragma kernel ChainLift" were read as
# its keyword and defined to 1)
KERNEL_PRAGMA = re.compile(r'^[ \t]*#pragma[ \t]+kernel[ \t]+(\w+)((?:[ \t]+\w+)*)', re.M)


def check_kernels(fxc, pairs):
    """Compile every kernel of each shader as Unity does (its #pragma kernel keywords defined); print one line per kernel; 1 on any failure."""
    failed = 0
    for name, rel in pairs:
        text = open(os.path.join(PLAYER, rel), encoding='utf-8', errors='replace').read()
        for kernel, keywords in KERNEL_PRAGMA.findall(text):
            command = [fxc, '/nologo', '/T', 'cs_5_0', '/E', kernel, '/O3', '/I', '.', '/D', 'SHADER_API_D3D11=1']
            for keyword in keywords.split():
                command += ['/D', keyword + '=1']
            run = subprocess.run(command + ['/Fo', os.devnull, rel], cwd=PLAYER, capture_output=True, text=True)
            ok = run.returncode == 0
            failed += 0 if ok else 1
            print('%-10s %-18s %s' % (name, kernel, 'ok' if ok else 'FAILED'))
            if not ok:
                print('\n'.join([line for line in (run.stdout + run.stderr).splitlines() if 'error' in line][:5]))
    return 1 if failed else 0


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('--label', default='', help='the change this row measures')
    parser.add_argument('--kernel', default='March')
    parser.add_argument('--log', help='Markdown file to append one row per shader to')
    parser.add_argument('--relink', action='store_true',
                        help='refresh tests/WeatherPlayer/Assets/Linked from the manifests first (the product sources as they are now)')
    parser.add_argument('--all-kernels', action='store_true',
                        help='compile every "#pragma kernel NAME [DEFINES]" of each shader with its defines; exit 1 if any fails')
    parser.add_argument('shaders', nargs='*', help='name=path (relative to tests/WeatherPlayer); default fs3 and product')
    args = parser.parse_args()
    if args.relink:
        sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
        import build_weather_player
        build_weather_player.copy_in()
    pairs = [s.split('=', 1) for s in args.shaders] if args.shaders else list(DEFAULTS.items())
    fxc = find_fxc()
    if args.all_kernels:
        return check_kernels(fxc, pairs)
    rows = [stats(fxc, name, rel, args.kernel) for name, rel in pairs]
    for r in rows:
        print('%-10s %-8s temps %3d  slots %6d  tex %4d  cb[idx] %4d  fxc %.0f s' % (r['name'], r['kernel'], r['temps'], r['slots'], r['tex'],
                                                                                 r['cb_indexed'], r['fxc_s']))
    if args.log:
        new = not os.path.exists(args.log)
        with open(args.log, 'a', encoding='utf-8') as f:
            if new:
                f.write('| time | change | shader | kernel | dcl_temps | instruction slots | texture instr. | indexed cbuffer reads | fxc s |\n')
                f.write('|---|---|---|---|---|---|---|---|---|\n')
            stamp = datetime.datetime.now().strftime('%m-%d %H:%M')
            for r in rows:
                f.write('| %s | %s | %s | %s | %d | %d | %d | %d | %.0f |\n' % (stamp, args.label, r['name'], r['kernel'], r['temps'], r['slots'],
                                                                              r['tex'], r['cb_indexed'], r['fxc_s']))
    return 0


if __name__ == '__main__':
    sys.exit(main())
