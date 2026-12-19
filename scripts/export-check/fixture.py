from pathlib import Path
import subprocess as sp,sys,hashlib
f=Path('lesson.mkv')
seed='marker.mkv'
def run(*args):
    sp.run(['ffmpeg','-nostdin','-v','error','-n',*args],check=True)
if not f.exists():
    run('-f','lavfi','-i','testsrc2=s=1280x720:r=20:d=10','-vf',"drawbox=0:0:200:200:blue:t=fill,drawbox=0:0:200:200:red:t=fill:enable='gte(t,5)'",'-g','40','-bf','0','-c:v','libx264','-preset','veryfast','-threads','2','-b:v','950k',seed)
    run('-stream_loop','179','-i',seed,'-c','copy',str(f))
with f.open('rb') as h:print('FIXTURE',f.stat().st_size,hashlib.file_digest(h,'sha256').hexdigest())
