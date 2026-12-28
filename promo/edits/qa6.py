from new import *
import subprocess as sp,imageio_ffmpeg as ff
def audio(p):return sp.check_output([ff.get_ffmpeg_exe(),'-loglevel','error','-i',p,'-map','0:a','-c','copy','-f','adts','-'])
for n,i,seq in [('Lineup-v2',768,[170,587,591]),('Duel',792,[124,220,319,463,483,631]),('Gravity-v2',772,[0,284,375,512,610,705,916,990,1070,1203,1250,1410,1599,1730,1790])]:
 v=c.VideoCapture(n+'.mp4');print(n,v.get(7),audio(n+'.mp4')==audio(path(i)));a=[]
 for j in seq:
  v.set(1,j);f=v.read()[1];a.append(c.resize(f,(236,177 if i!=792 else 244)))
 c.imwrite(n+'-qa.jpg',np.vstack([np.hstack(a[k:k+3]) for k in range(0,len(a),3)]))
