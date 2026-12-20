import json,subprocess as sp,sys
info=json.loads(sp.check_output(['ffprobe','-v','error','-show_packets','-show_entries','packet=codec_type,pts_time,dts_time,duration_time','-of','json',sys.argv[1]]))
ends=[]
for t in ('video','audio'):
 p=[x for x in info['packets'] if x['codec_type']==t]
 pts=[float(x['pts_time']) for x in p]
 dts=[float(x['dts_time']) for x in p if 'dts_time' in x]
 assert p and all(x<y for x,y in zip(pts,pts[1:])) and all(x<y for x,y in zip(dts,dts[1:]))
 duration=1/30 if t=='video' else 1024/48000
 ends.append(pts[-1]+float(p[-1].get('duration_time',duration)))
 print('TIMES',t,len(p),min(pts),max(pts),ends[-1],'maxGap',max(y-x for x,y in zip(pts,pts[1:])))
print('TAIL_MS',round((ends[0]-ends[1])*1000,2))
assert abs(ends[0]-ends[1])<0.150
