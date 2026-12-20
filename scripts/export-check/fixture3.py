from pathlib import Path
import subprocess as sp
if not Path("course.mkv").exists():
 sp.run(["ffmpeg","-v","error","-nostdin","-n","-f","lavfi","-i","testsrc2=s=640x360:r=20:d=320","-f","lavfi","-i","aevalsrc='if(between(mod(t,3.2),0.30,0.38),0.5*sin(2*PI*600*t),0)':s=48000:d=320","-vf","drawbox=x=0:y=0:w=96:h=96:color=black:t=fill,drawbox=x=0:y=0:w=96:h=96:color=white:t=fill:enable='between(mod(t+0.001,3.2),0.3,0.39)'","-g","32","-keyint_min","32","-sc_threshold","0","-bf","0","-c:v","libx264","-crf","10","-preset","veryfast","-threads","2","-ac","2","-c:a","aac","-b:a","160k","-live","1","-cluster_time_limit","1000","course.mkv"],check=True)
print("INPUT",Path('course.mkv').stat().st_size)
