"""Rebuild the two original QNX tools using an owner's QNX 6.5 x86 SDK.

The desktop apps already embed verified payloads; an SDK is only needed when
changing the native C source. Set QNX_HOST/QNX_TARGET and, if needed, QNX_CC.
This script never connects to a vehicle or distributes SDK libraries.
"""
import hashlib,json,os,shlex,subprocess
from pathlib import Path

ROOT=Path(__file__).resolve().parent
def main():
    compiler=shlex.split(os.environ.get('QNX_CC','qcc -Vgcc_ntox86'))
    output=ROOT/'payload';output.mkdir(exist_ok=True)
    records=[]
    for source,target,options in [('ready_agent.c','ready_agent',[]),('ready_once.c','libnbt_ready_once.so',['-shared','-fPIC'])]:
        src=ROOT/'native'/source;destination=output/target
        subprocess.run(compiler+['-D_FILE_OFFSET_BITS=64','-O2','-Wall',*options,str(src),'-o',str(destination)],check=True)
        data=destination.read_bytes()
        if data[:7]!=b'\x7fELF\x01\x01\x01':raise ValueError('Expected ELF32 little-endian QNX x86 payload')
        records.append({'file':target,'size':len(data),'sha256':hashlib.sha256(data).hexdigest(),'source_sha256':hashlib.sha256(src.read_bytes()).hexdigest()})
    manifest={'version':'0.1.0','supported_hmi_sha256':'554b67d4d6317cfb1715d544874fae8ddd2c975be503c9e2514e2dc2f3a0d693','files':records}
    (output/'manifest.json').write_text(json.dumps(manifest,indent=2)+'\n')
    print(json.dumps(records))
if __name__=='__main__':main()
