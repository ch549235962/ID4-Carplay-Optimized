"""Local lifecycle acceptance: two short boots, complete stop and no revival.

Explicitly starts/stops this simulator; never opens a browser or resets radio.
Also checks that the dedicated Linux compiler stays stopped.
"""
import contextlib
import io
import json
from pathlib import Path
import subprocess
import time
import controller

ROOT=Path(__file__).resolve().parent
PORTS=(2223,2225,8876,8877,8878,17000,27871,27872)


def stopped():
    state=controller.status()
    assert state['stop_complete'] and not state['project_processes'],state['project_processes']
    arguments=['/usr/sbin/lsof','-nP','-a','-sTCP:LISTEN','-Fpn']
    for port in PORTS:arguments.append('-iTCP:'+str(port))
    listeners=subprocess.run(arguments,capture_output=True,text=True,timeout=4)
    assert listeners.returncode in (0,1), 'Listener inventory failed'
    assert not listeners.stdout.strip(), 'Runtime port is still listening'
    assert not (ROOT.parent/'NBT-Original/vm/ram.bin').exists(), 'Shared RAM not released'
    return state


def main():
    result={'passed':False,'cycles':[]}
    try:
        for index in range(2):
            with contextlib.redirect_stdout(io.StringIO()):controller.start()
            time.sleep(2)
            captured=controller.project_processes.public(controller.project_processes.inventory())
            began=time.monotonic()
            with contextlib.redirect_stdout(io.StringIO()):controller.stop()
            elapsed=round(time.monotonic()-began,3);stopped()
            result['cycles'].append({'index':index+1,'owned_processes_before':captured,'stop_seconds':elapsed})
            print(json.dumps(result['cycles'][-1]),flush=True)
        began=time.monotonic()
        with contextlib.redirect_stdout(io.StringIO()):controller.stop()
        result['repeat_stop_seconds']=round(time.monotonic()-began,3)
        for _ in range(12):time.sleep(1);stopped()
        result.update(passed=True,revival_observation_seconds=12,runtime_ports_closed=list(PORTS))
    finally:
        with contextlib.redirect_stdout(io.StringIO()):controller.stop()
        path=ROOT/'stop-verification.json';path.write_text(json.dumps(result,indent=2));path.chmod(0o600)
    print(json.dumps(result),flush=True)


if __name__=='__main__':main()
