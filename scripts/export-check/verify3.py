import sys,json,subprocess as sp,array,hashlib
def run(*args):
 return sp.check_output(args)
for n in [1,12]:
 for k in range(3):
  path=sys.argv[1]+str(n)+"-"+str(k)+".mp4"
  info=json.loads(run("ffprobe","-v","error","-show_packets","-show_streams","-show_entries","packet=stream_index,pts_time,dts_time,duration_time:stream=index,codec_type,start_time,duration","-of","json",path))
  durations=[]
  for stream in info["streams"]:
   packets=[p for p in info["packets"] if p['stream_index']==stream['index']]
   assert packets and all(float(p['duration_time'])>0 for p in packets)
   assert all(float(x['dts_time'])<float(y['dts_time']) for x,y in zip(packets,packets[1:]))
   assert len({p['pts_time'] for p in packets})==len(packets)
   durations.append(float(stream['duration']))
  assert len(durations)==2 and max(abs(d-19.2) for d in durations)<.051,durations
  cmd=['ffmpeg','-v','error','-nostdin','-xerror','-i',path]
  v=run(*cmd,'-map','0:v:0','-vf','crop=64:64:0:0,scale=1:1,format=gray','-fps_mode','passthrough','-f','rawvideo','-')
  a=run(*cmd,'-map','0:a:0','-ac','1','-ar','48000','-f','f32le','-')
  pcm=array.array('f',a)
  assert len(v)==384 and abs(len(pcm)-921600)<=1024,(len(v),len(pcm))
  diffs=[]
  for i in range(12):
   vid=[j for j,b in enumerate(v[i*32:(i+1)*32]) if b>150]
   aud=[j for j,b in enumerate(pcm[i*76800:(i+1)*76800]) if abs(b)>.05]
   assert vid and aud and 5<=min(vid)<=8 and max(vid)<=9 and .23<=min(aud)/48000<.39 and max(aud)/48000<.47,(i,vid,aud[:2],aud[-2:])
   diffs.append(round(min(vid)*50-min(aud)/48,1))
  print('VERIFY',n,k,'frames',len(v),'duration',durations,'offset_ms',diffs,'hash',hashlib.sha256(v+a).hexdigest())
  assert max(map(abs,diffs))<=55,diffs
