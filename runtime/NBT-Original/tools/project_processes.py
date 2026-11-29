"""Inventory and stop local simulator workers even after their PID files change.

Only the current user's exact workspace executables/scripts are recognized.
Never log command lines: old receiver arguments can contain credentials.
The dedicated cross-build VM is identified separately and never force-killed.
System Bluetooth is outside this scope.
"""
import os
from pathlib import Path
import shlex
import signal
import subprocess
import time

BASE = Path(__file__).resolve().parents[2]


def classify(command, base=BASE):
    try: args = shlex.split(command)
    except ValueError: return None
    if not args: return None
    base = Path(base)
    if args[0] == str(base/'NBT-Original/renderer/nbt-glhost-macos'): return 'renderer'
    if args[0] == '/Applications/MacPlay.app/Contents/Resources/runtime/MacPlayReceiver.app/Contents/MacOS/MacPlayReceiver' and str(base/'MacPlay-NBT/engine/main.js') in args[1:]: return 'receiver'
    executable = Path(args[0]).name.lower()
    scripts = {
        str(base/'NBT-Original/tools/viewer.py'): 'viewer',
        str(base/'NBT-Original/tools/video_metrics.py'): 'metrics',
        str(base/'NBT-Original/tools/carplay_input.mjs'): 'input',
        str(base/'MacPlay-NBT/tools/supervisor.py'): 'supervisor',
        str(base/'CarPlay-QNX-Native/tools/live_qnx_video.mjs'): 'video-bridge',
    }
    if executable.startswith('python') or executable == 'node':
        rest = args[1:]
        if rest[:1] == ['-u']: rest = rest[1:]
        if rest and rest[0] in scripts: return scripts[rest[0]]
    if executable.startswith('qemu-system-i386'):
        try:
            if args[args.index('-name')+1] == 'BMW-NBT-Original' and Path(args[args.index('-kernel')+1]).parent == base/'NBT-Original/vm': return 'qemu'
        except (ValueError, IndexError): pass
    if executable == 'qemu-system-x86_64':
        try:
            disk='file='+str(base/'NBT-Dev-Cross/vm/debian-build.qcow2')
            if args[args.index('-name')+1]=='NBT-Linux-Cross-Build' and any(arg==disk or arg.startswith(disk+',') for arg in args): return 'build-vm'
        except (ValueError,IndexError): pass
    if executable == 'ssh' and '-F' in args and 'nbt-native' in args:
        try:
            if args[args.index('-F')+1] == str(base/'CarPlay-QNX-Native/build/nbt_ssh_config'): return 'guest-transport'
        except IndexError: pass
    if executable == 'java' and 'com.playport.server.MainKt' in args and any(str(base/'CarPlay-Wireless/playport') in arg for arg in args): return 'legacy-receiver'
    if args[0] == str(base/'CarPlay-Wireless/playport/macos/bt-bridge/bt-bridge'): return 'legacy-bluetooth'
    return None


def processes():
    result = subprocess.run(['/bin/ps', '-axo', 'pid=,ppid=,uid=,stat=,args='],
                            capture_output=True, text=True, timeout=3, check=True)
    rows = {}
    for line in result.stdout.splitlines():
        fields = line.strip().split(None, 4)
        if len(fields) != 5: continue
        pid, parent, uid, state, command = fields
        if not all(x.isdigit() for x in (pid, parent, uid)): continue
        if int(uid) != os.getuid() or state.startswith('Z') or int(pid) in (0,1,os.getpid()): continue
        rows[int(pid)] = dict(pid=int(pid), parent=int(parent), command=command,
                              kind=classify(command))
    # Remember active children before their receiver exits and reparents them.
    changed = True
    while changed:
        changed = False
        for row in rows.values():
            if row['kind'] is None and rows.get(row['parent'], {}).get('kind') in (
                    'receiver', 'legacy-receiver', 'supervisor', 'video-bridge', 'guest-transport', 'child'):
                row['kind'] = 'child'; changed = True
    return rows


def inventory():
    return [row for row in processes().values() if row['kind']]


def public(rows):
    return [{'pid': row['pid'], 'kind': row['kind']} for row in rows]


def stop_remaining(captured=(), grace=3):
    """Revalidate PID and command before each signal; force only host workers."""
    targets = {row['pid']: row for row in captured if row['kind'] not in ('qemu','build-vm')}
    for row in inventory():
        if row['kind'] not in ('qemu','build-vm'): targets[row['pid']] = row

    def remaining():
        current = processes()
        return [old for pid, old in targets.items() if pid in current
                and current[pid]['command'] == old['command']]

    def send(rows, sig):
        # Re-read again, as a process may have exited or a PID been reused.
        live = {row['pid'] for row in remaining()}
        for row in rows:
            if row['pid'] in live:
                try: os.kill(row['pid'], sig)
                except ProcessLookupError: pass

    send(remaining(), signal.SIGTERM)
    deadline = time.monotonic()+grace
    while remaining() and time.monotonic()<deadline: time.sleep(.1)
    send(remaining(), signal.SIGKILL)
    deadline = time.monotonic()+2
    while remaining() and time.monotonic()<deadline: time.sleep(.1)
    if remaining(): raise RuntimeError('部分项目后台进程仍未退出，请检查进程状态。')
    return len(targets)
