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
durations=[45,320,402,358,296,443,245,384,488,320,360,239]
files=[Path(f'take{i}.mkv') for i in range(12)]
def prepare():
    for i,color in enumerate(('red','blue')):
        run('-f','lavfi','-i','testsrc=size=1920x1080:rate=20:duration=4','-vf',f'drawbox=x=0:y=0:w=100:h=100:color={color}:t=fill','-pix_fmt','yuv420p','-c:v','libx264','-preset','veryfast','-bf','0','-g','40',f'{color}.mp4')
    for i,f in enumerate(files):
        run('-stream_loop','-1','-i',('red','blue')[i%2]+'.mp4','-f','lavfi','-i',f'sine=frequency={440+440*(i%2)+2*(i//2)}:sample_rate=48000','-t',str(durations[i]),'-map','0:v','-map','1:a','-c:v','copy','-ac','2','-c:a','aac','-b:a','192k','-live','1','-cluster_time_limit','1000',f)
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
def checkCopies(p, log, label):
    shifted=label in ('run1','run2')
    pad=640 if shifted else 0
    got=packets(p)
    expected=0
    for i,d in enumerate(durations):
        start=sum(durations[:i])*48000
        if (start+pad)%1024:continue
        src=packets(files[i])
        left=24 if shifted else 0
        right=d*48000//1024-24
        if not shifted:right=right//3*3
        dest=(start+pad)//1024
        assert len(src)==1+(d*48000+1023)//1024
        assert got[1+dest+left:1+dest+right]==src[1+left:1+right],(label,i,dest,len(got))
        expected+=right-left
        print('Copy span',label,i+1,right-left,flush=True)
    assert len(got)==1+(187200000+pad+1023)//1024
    assert f'Smart join verified: {expected*1024}/187200000' in log
    print(label,expected,'copied AAC packets matched, initial trim',1024+pad,flush=True)
    header=sp.check_output(['ffprobe','-v','error','-select_streams','a:0','-show_packets','-read_intervals','%+#1','-show_entries','packet=pts:packet_side_data=skip_samples','-of','json',p])
    first=json.loads(header)['packets'][0]
    assert first['pts']==-1024-pad and first['side_data_list'][0]['skip_samples']==1024+pad,first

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
        transition(p,sum(durations[:i]),(440 if i%2 else 880)+2*((i-1)//2),(880 if i%2 else 440)+2*(i//2))
    sp.run(['ffmpeg','-nostdin','-v','error','-xerror','-i',p,'-map','0:v','-map','0:a','-f','null','-'],check=True)
    print(label,'DECODE PASS',flush=True)
    checkCopies(p, log, label)
    assert 'on 4 workers' in log
def pulse_fixture(path,duration,i):
    left = f"0.04*sin(2*PI*{487+i*20}*t)+0.72*max(0\\,1-abs(mod(n\\,48000)-{6000+i*240})/24)"
    right = f"0.04*sin(2*PI*{823+i*24}*t)-0.72*max(0\\,1-abs(mod(n\\,48000)-{30000+i*130})/24)"
    color = ('red','blue')[i%2]
    run('-f','lavfi','-i',f'color={color}:s=128x72:r=20:d={duration}',
        '-f','lavfi','-i',f'aevalsrc={left}|{right}:s=48000:d={duration}',
        '-c:v','libx264','-bf','0','-g','40','-preset','veryfast','-c:a','aac',
        '-b:a','192k','-live','1','-cluster_time_limit','1000',path)

def check_pulses(p,durations):
    cmd=['ffmpeg','-nostdin','-v','error','-xerror','-i',p,'-map','0:a:0','-f','f32le','pipe:1']
    worst=0
    peaks=[]
    with sp.Popen(cmd, stdout=sp.PIPE) as ff:
        try:
            for i,duration in enumerate(durations):
                for j in range(duration):
                    block=array.array('f',ff.stdout.read(96000*4))
                    assert len(block)==96000
                    for ch,at in enumerate((6000+i*240,30000+i*130)):
                        a=block[ch::2]
                        lo,hi=min(a),max(a)
                        spike=hi if ch==0 else lo
                        assert -.99<lo<hi<.99 and abs(spike)>.5,(i,j,ch,lo,hi)
                        peaks.append(abs(spike))
                        worst=max(worst,abs(a.index(spike)-at))
            assert len(ff.stdout.read())<1024*8
            assert ff.wait()==0
        finally:
            if ff.poll() is None:ff.kill()
    print('Pulse markers',len(peaks),'max error in samples',worst,'min peak',min(peaks),flush=True)
    assert worst<=2

def pulses(dll):
    durations=[29,32,42,38,32,43,29,40,48,32,40,51]
    print('Pulse fixture durations',durations,'total',sum(durations),flush=True)
    for i,(f,seconds) in enumerate(zip(files,durations)):
        pulse_fixture(f,seconds,i)
    export('pulse',dll)
    log=Path('pulse.log').read_text(encoding='utf8')
    p=Path(re.search('RESULT=(.*)',log)[1])
    assert 'Smart join verified:' in log and 'completed=True' in log
    assert 'AAC alignment: 640 extra priming samples, MP4 skip 1664' in log
    expected=[]
    for i,f in enumerate(files):
        assert digest(next(p.parent.rglob(f'{i}.mkv')))==digest(f)
        expected+=hashes(f)
    assert len(expected)==20*sum(durations) and hashes(p)==expected
    assert checkAudio(p,sum(durations),True)==48000*sum(durations)
    check_pulses(p,durations)
    sp.run(['ffmpeg','-nostdin','-v','error','-xerror','-i',p,'-map','0:v','-map','0:a','-f','null','-'],check=True)
    print('Pulse project DECODE PASS, sources, video and audio timing verified',flush=True)

if __name__=='__main__':
    if sys.argv[1]=='--pulses':
        pulses(sys.argv[2]);sys.exit(0)
    print(platform.platform(),os.cpu_count(),flush=True)
    prepare()
    for i,tool in enumerate(sys.argv[1:]):
        print('Run',i,tool,flush=True)
        export('run'+str(i),tool)
    matched=[]
    for i in range(1,len(sys.argv)):
        label='run'+str(i-1)
        verify(label)
        log=Path(label+'.log').read_text(encoding='utf8')
        output=Path(re.search('RESULT=(.*)',log)[1])
        fingerprint=hashlib.sha256()
        proc=sp.Popen(['ffprobe','-v','error','-select_streams','a:0','-show_packets','-show_entries','packet=pts,dts,duration,data_hash','-show_data_hash','sha256','-of','compact=p=0',output],stdout=sp.PIPE)
        for row in proc.stdout:fingerprint.update(row)
        assert proc.wait()==0
        matched.append(fingerprint.hexdigest())
        print(label,'AAC timing and payload fingerprint',matched[-1],flush=True)
    assert matched[0]==matched[3] and matched[1]==matched[2]
