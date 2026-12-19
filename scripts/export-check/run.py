import array, math, cmath,hashlib, json, sys, re, subprocess as sp
from pathlib import Path
from functools import lru_cache
@lru_cache(maxsize=40)
def digest(p):
    with open(p,'rb') as f: return hashlib.file_digest(f,'sha256').hexdigest()
@lru_cache(maxsize=40)
def hashes(p):
    proc=sp.Popen(['ffprobe','-v','error','-select_streams','v:0','-show_packets','-show_data_hash','sha256','-show_entries','packet=pts_time,dts_time,duration_time,data_hash','-of','csv=p=0',p],stdout=sp.PIPE,text=True)
    data=[]
    for i,row in enumerate(proc.stdout):
        pts,dts,dur,h=row.strip().split(',')
        assert abs(float(dur)-.05)<.00001 and abs(float(pts)-i/20)<.00001 and dts==pts,(p,i,row)
        assert h.startswith('SHA256:') and len(h)==71
        data.append(bytes.fromhex(h[7:]))
    assert proc.wait()==0
    return data
def checkAudio(p,dur,strict):
    proc=sp.Popen(['ffprobe','-v','error','-select_streams','a:0','-show_packets','-show_entries','packet=pts,dts,duration','-of','compact=p=0:nk=1',p],stdout=sp.PIPE,text=True)
    end=None
    for row in proc.stdout:
        if not row.strip():continue
        a,b,c,*_=row.strip().split('|')
        assert a==b and int(c)>0
        assert end is None or int(a)==end,(a,end)
        end=int(a)+int(c)
    assert proc.wait()==0 and abs(end-dur*48000)<(1 if strict else 1025),(dur,end)
    return end
def transition(p,pos,left,right):
    seq=['ffmpeg','-nostdin','-v','error','-xerror','-ss',str(pos-.5),'-i',p,'-t','1']
    v=sp.check_output([*seq,'-an','-vf','crop=2:2:4:4','-pix_fmt','rgb24','-fps_mode','passthrough','-f','rawvideo','pipe:1'])
    assert len(v)==240 and all(v[12*i+(0 if (i<10)==(left<600) else 2)]>180 for i in range(20)),(pos,v[:12],v[-12:])
    raw=array.array('f',sp.check_output([*seq,'-vn','-ar','48000','-ac','2','-f','f32le','pipe:1']))
    assert len(raw)==96000
    def power(a,f):
        return abs(sum(x*cmath.exp(1j*i*f*math.tau/48000) for i,x in enumerate(a)))
    offsets=[]
    for ch in range(2):
        a=raw[ch::2]
        for k in range(0,47744,256):assert max(map(abs,a[k:k+256]))>.02,(pos,k)
        flip=next(i for i in range(23040,24960,12) if power(a[i-240:i+240],right)>power(a[i-240:i+240],left))
        offsets.append((flip-24000)/48)
    assert max(map(abs,offsets))<2,(pos,offsets)
    print('Join',pos,'seconds, estimated L/R offset (ms)', offsets,flush=True)
import os,platform
def run(*args):
    sp.run(['ffmpeg','-v','error','-nostdin','-n',*args],check=True)
files=[Path(f'take{i}.mkv') for i in range(12)]
def prepare():
    for i,color in enumerate(('red','blue')):
        run('-f','lavfi','-i','testsrc=size=1920x1080:rate=20:duration=4','-vf',f'drawbox=x=0:y=0:w=100:h=100:color={color}:t=fill','-pix_fmt','yuv420p','-c:v','libx264','-preset','veryfast','-bf','0','-g','40',f'{color}.mp4')
    for i,f in enumerate(files):
        run('-stream_loop','-1','-i',('red','blue')[i%2]+'.mp4','-f','lavfi','-i',f'sine=frequency={440+440*(i%2)+2*(i//2)}:sample_rate=48000','-t','325','-map','0:v','-map','1:a','-c:v','copy','-ac','2','-c:a','aac','-b:a','192k','-live','1','-cluster_time_limit','1000',f)
        print(f,digest(f),f.stat().st_size,flush=True)
    assert len(set(map(digest,files)))==12
def export(label,dll):
    log=Path(label+'.log')
    with log.open('w',encoding='utf8') as out:
        p=sp.run(['dotnet',dll,*files],stdout=out,stderr=sp.STDOUT)
    print(label,log.read_text(encoding='utf8',errors='replace')[-3000:],flush=True)
    p.check_returncode()

@lru_cache(maxsize=2)
def packets(p):
    a=sp.check_output(['ffprobe','-v','error','-select_streams','a:0','-show_packets','-show_entries','packet=data_hash','-show_data_hash','sha256','-of','compact=p=0',p])
    return re.findall(rb'data_hash=SHA256:([0-9a-f]{64})',a)
def checkCopies(p):
    first,ninth=packets(files[0]),packets(files[8])
    got=packets(p)
    assert len(first)==len(ninth)==15236 and len(got)==182814
    assert got[1:1+15210]==first[1:1+15210]
    assert got[1+121875+24:1+121875+15210]==ninth[1+24:1+15210]
    print('30396 copied AAC packets matched (clips 1 and 9)',flush=True)

def verify(label):
    log=Path(label+'.log').read_text(encoding='utf8')
    p=Path(re.search('RESULT=(.*)',log)[1])
    assert 'completed=True' in log and p.is_file()
    expected=[]
    for i,f in enumerate(files):
        assert digest(next(p.parent.rglob(f'{i}.mkv')))==digest(f)
        expected+=hashes(f)
    assert len(expected)==78000 and hashes(p)==expected
    assert checkAudio(p,3900,True)==187200000
    info=json.loads(sp.check_output(['ffprobe','-v','error','-show_entries','stream=codec_name,start_time,duration,nb_frames','-of','json',p]))['streams']
    print(label,'hash match',len(expected),info,flush=True)
    assert len(info)==2 and all(float(s['start_time'])==0 and abs(float(s['duration'])-3900)<0.0001 for s in info)
    for i in range(1,12):
        transition(p,i*325,(440 if i%2 else 880)+2*((i-1)//2),(880 if i%2 else 440)+2*(i//2))
    sp.run(['ffmpeg','-nostdin','-v','error','-xerror','-i',p,'-map','0:v','-map','0:a','-f','null','-'],check=True)
    print(label,'DECODE PASS',flush=True)
    checkCopies(p)
    assert 'Smart join verified: 31125504/187200000' in log
    assert 'on 4 workers' in log
if __name__=='__main__':
    print(platform.platform(),os.cpu_count(),flush=True)
    prepare()
    for i,tool in enumerate(sys.argv[1:]):
        print('Run',i,tool,flush=True)
        export('run'+str(i),tool)
    for i in range(1,len(sys.argv)):verify('run'+str(i-1))
