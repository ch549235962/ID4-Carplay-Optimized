"""Exercise orphan discovery and actual bounded worker shutdown, without a VM."""
import os
from pathlib import Path
import signal
import subprocess
import sys
import tempfile
import time
import unittest
from unittest.mock import patch
import project_processes as workers


class ProcessTests(unittest.TestCase):
    def test_exact_workspace_and_executable_required(self):
        base=Path('/tmp/nbt-test');renderer=str(base/'NBT-Original/renderer/nbt-glhost-macos')
        self.assertEqual(workers.classify(renderer,base),'renderer')
        self.assertIsNone(workers.classify('/bin/zsh -c "'+renderer+'"',base))
        self.assertIsNone(workers.classify(renderer+'-other',base))
        self.assertIsNone(workers.classify(renderer.replace('nbt-test','other'),base))
        self.assertEqual(workers.classify('/usr/bin/python3 '+str(base/'NBT-Original/tools/viewer.py'),base),'viewer')
        self.assertIsNone(workers.classify('/usr/bin/python3 -c "'+str(base/'NBT-Original/tools/viewer.py')+'"',base))
        self.assertIsNone(workers.classify('/opt/homebrew/bin/qemu-system-x86_64 -name NBT-Linux-Cross-Build',base))
        build='/opt/homebrew/bin/qemu-system-x86_64 -name NBT-Linux-Cross-Build -drive file='+str(base/'NBT-Dev-Cross/vm/debian-build.qcow2')+',format=qcow2'
        self.assertEqual(workers.classify(build,base),'build-vm')
        self.assertIsNone(workers.classify(build.replace('/tmp/nbt-test/','/tmp/other/'),base))
        self.assertIsNone(workers.classify('/Applications/MacPlay.app/Contents/MacOS/MacPlay',base))

    def test_inventory_ignores_other_users_and_defunct_processes(self):
        command=str(workers.BASE/'NBT-Original/renderer/nbt-glhost-macos');uid=os.getuid()
        rows=f'101 1 {uid} S {command}\n102 1 {uid+1} S {command}\n103 1 {uid} Z {command}\n104 1 {uid} S {command}\n'
        reply=subprocess.CompletedProcess([],0,rows,'')
        with patch.object(workers.subprocess,'run',return_value=reply):
            self.assertEqual([x['pid'] for x in workers.inventory()],[101,104])

    def test_reused_pid_is_not_signalled(self):
        captured=[{'pid':123,'kind':'renderer','command':'old-owned-command'}]
        with patch.object(workers,'processes',return_value={123:{'pid':123,'command':'new-unrelated-command','kind':None}}),patch.object(workers.os,'kill') as kill:
            workers.stop_remaining(captured,grace=0)
        kill.assert_not_called()

    def test_virtual_machines_are_never_force_killed_by_worker_sweep(self):
        rows=[{'pid':120,'kind':'qemu','command':'vm-a'},
              {'pid':121,'kind':'build-vm','command':'vm-b'}]
        with patch.object(workers,'processes',return_value={r['pid']:r for r in rows}),patch.object(workers.os,'kill') as kill:
            workers.stop_remaining(rows,grace=0)
        kill.assert_not_called()

    def test_missing_pid_file_and_stubborn_worker_are_cleaned(self):
        with tempfile.TemporaryDirectory() as directory:
            base=Path(directory);script=base/'NBT-Original/tools/viewer.py';script.parent.mkdir(parents=True)
            ready=base/'ready'
            script.write_text('import signal,time\nfrom pathlib import Path\nsignal.signal(signal.SIGTERM,signal.SIG_IGN)\nPath('+repr(str(ready))+').touch()\nwhile True: time.sleep(.1)\n')
            child=subprocess.Popen([sys.executable,str(script)],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
            try:
                until=time.monotonic()+3
                while not ready.exists() and time.monotonic()<until:time.sleep(.02)
                self.assertTrue(ready.exists())
                classify=workers.classify
                with patch.object(workers,'classify',side_effect=lambda command:classify(command,base)):
                    self.assertIn(child.pid,[row['pid'] for row in workers.inventory()])
                    workers.stop_remaining(grace=.15)
                self.assertEqual(child.wait(timeout=3),-signal.SIGKILL)
                self.assertFalse((base/'NBT-Original/vm/viewer.pid').exists())
            finally:
                if child.poll() is None:child.kill();child.wait()


if __name__=='__main__':unittest.main()
