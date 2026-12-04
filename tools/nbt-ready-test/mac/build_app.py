"""Build a native Apple Silicon app with the existing verified core bundled offline."""
from pathlib import Path
import os,plistlib,shutil,subprocess,json

ROOT=Path(__file__).resolve().parents[1]
APP=ROOT/'dist/mac/NBT Ready Test.app'
CONTENTS=APP/'Contents'
env=os.environ.copy();env.update({'DOTNET_CLI_TELEMETRY_OPTOUT':'1','DOTNET_GENERATE_ASPNET_CERTIFICATE':'false','DOTNET_CLI_HOME':str(ROOT/'build/dotnet-home'),'NUGET_PACKAGES':str(ROOT/'build/nuget')})
DOTNET=os.environ.get('DOTNET') or shutil.which('dotnet') or str(ROOT/'build/dotnet/dotnet')
def main():
    subprocess.run([DOTNET,'publish',str(ROOT/'mac/backend/NbtReady.MacBackend.csproj'),'-c','Release','-r','osx-arm64','-p:DebugType=None','-p:DebugSymbols=false','-o',str(ROOT/'dist/mac-backend'),'--nologo'],env=env,check=True)
    (CONTENTS/'MacOS').mkdir(parents=True,exist_ok=True)
    resources=CONTENTS/'Resources';(resources/'Backend').mkdir(parents=True,exist_ok=True)
    backend=resources/'Backend/NBTReadyBackend';shutil.copy2(ROOT/'dist/mac-backend/NBTReadyBackend',backend);backend.chmod(0o755)
    front=CONTENTS/'MacOS/NBTReadyMac'
    subprocess.run(['/usr/bin/swiftc','-swift-version','5','-O','-parse-as-library','-target','arm64-apple-macos14.0','-framework','SwiftUI','-framework','AppKit',str(ROOT/'mac/MacApp.swift'),'-o',str(front)],check=True)
    front.chmod(0o755)
    plist={'CFBundleName':'NBT Ready Test','CFBundleDisplayName':'NBT 菜单就绪测试','CFBundleIdentifier':'com.nbtready.test.mac','CFBundleExecutable':'NBTReadyMac','CFBundlePackageType':'APPL','CFBundleShortVersionString':'0.1.0','CFBundleVersion':'1','LSMinimumSystemVersion':'14.0','NSHighResolutionCapable':True,'NSLocalNetworkUsageDescription':'通过 ENET 连接你自己的 BMW NBT 主机，进行 SSH 诊断、一次性就绪事件测试和网关恢复。','NSHumanReadableCopyright':'NBT Ready Test contributors · Experimental build'}
    with (CONTENTS/'Info.plist').open('wb') as f:plistlib.dump(plist,f)
    (CONTENTS/'PkgInfo').write_bytes(b'APPL????')
    for name in ['LICENSE.txt','第三方说明.txt']:
        shutil.copy2(ROOT/name,resources/name)
    licenses=resources/'licenses';licenses.mkdir(exist_ok=True)
    for package in ['microsoft.netcore.app.runtime.osx-arm64','bouncycastle.cryptography','microsoft.extensions.logging.abstractions','microsoft.extensions.dependencyinjection.abstractions']:
        for version in (ROOT/'build/nuget'/package).glob('*'):
            for p in version.iterdir():
                if p.name.upper().startswith(('LICENSE','THIRD-PARTY-NOTICES')):shutil.copy2(p,licenses/(package+'-'+version.name+'-'+p.name))
    shutil.copy2(ROOT/'mac/licenses/SSH.NET-LICENSE.txt',licenses/'SSH.NET-LICENSE.txt')
    entitlements=ROOT/'mac/entitlements.plist'
    with entitlements.open('wb') as f:plistlib.dump({'com.apple.security.cs.allow-jit':True},f)
    subprocess.run(['/usr/bin/codesign','--force','--sign','-','--entitlements',str(entitlements),str(backend)],check=True)
    subprocess.run(['/usr/bin/codesign','--force','--sign','-',str(APP)],check=True)
    subprocess.run(['/usr/bin/codesign','--verify','--deep','--strict',str(APP)],check=True)
    print(json.dumps({'app':str(APP),'architecture':'arm64','signed':'ad-hoc, not notarized'},ensure_ascii=False))
if __name__=='__main__':main()
