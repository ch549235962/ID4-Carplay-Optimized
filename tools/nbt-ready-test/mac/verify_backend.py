"""Exercise the packaged Mac backend without connecting to any vehicle."""
from pathlib import Path
import json,subprocess,threading,queue,zipfile,time
ROOT=Path(__file__).resolve().parents[1]
OUT=ROOT/'build/mac-tests';OUT.mkdir(exist_ok=True)
EXE=ROOT/'dist/mac/NBT Ready Test.app/Contents/Resources/Backend/NBTReadyBackend'
p=subprocess.Popen([str(EXE)],stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,bufsize=1)
events=queue.Queue();messages=[]
def reader():
    for line in p.stdout:
        try:events.put(json.loads(line))
        except ValueError:events.put({'type':'invalid','text':line})
threading.Thread(target=reader,daemon=True).start()
def wait(predicate,seconds=20):
    deadline=time.monotonic()+seconds
    while time.monotonic()<deadline:
        m=events.get(timeout=max(.1,deadline-time.monotonic()));messages.append(m)
        if predicate(m):return m
    raise TimeoutError('RPC timeout')
def send(op,**fields):
    ident=str(len(messages))+'-'+op
    p.stdin.write(json.dumps({'id':ident,'op':op,**fields})+'\n');p.stdin.flush()
    return wait(lambda m:m.get('type')=='result' and m.get('id')==ident)
try:
    ready=wait(lambda m:m.get('type')=='ready');assert Path(ready['logFolder']).is_dir()
    info=send('info');assert info['ok'] and isinstance(info['interfaces'],list)
    secret='MAC_RPC_PASSWORD_MUST_NEVER_APPEAR'
    failed=send('check',host='8.8.8.8',port=22,password=secret,interface='',gateway='');assert not failed['ok']
    # busy=false follows the result in the protocol; let the operation task finish.
    time.sleep(.1)
    target=OUT/'rpc-logs.zip'
    if target.exists():target.unlink()
    exported=send('export',path=str(target));assert exported['ok']
    with zipfile.ZipFile(target) as z:
        assert z.testzip() is None and 'operations.log' in z.namelist()
        assert all(secret.encode() not in z.read(n) for n in z.namelist())
    time.sleep(.1);send('quit');p.stdin.close();p.wait(timeout=10);assert p.returncode==0
    report={'backend_started':True,'inventory_rpc':True,'external_host_rejected':True,'export_zip_valid':True,'password_excluded':True,'clean_exit':True,'private_log_folder':Path(ready['logFolder']).stat().st_mode&0o777==0o700}
    assert report['private_log_folder']
    (OUT/'rpc-validation.json').write_text(json.dumps(report,indent=2)+'\n');print(json.dumps(report))
finally:
    if p.poll() is None:p.terminate();p.wait(timeout=5)
