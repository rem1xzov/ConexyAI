from scan import *
import subprocess as sp,imageio_ffmpeg as ff
def sound(p):return sp.check_output([ff.get_ffmpeg_exe(),'-loglevel','error','-i',p,'-map','0:a','-c','copy','-f','adts','-'])
a=[]
for i,n,j in [(6,'Hypergamy',0),(7,'Protest',118),(7,'Protest',200),(9,'Conexy',174),(9,'Conexy',555)]:
 v=c.VideoCapture(n+'.mp4');v.set(1,j);f=v.read()[1];print(n,sound(path(i))==sound(n+'.mp4'));a.append(c.resize(f[300:1748] if i==6 else f[262:762] if i==7 else f,(240,300 if i==6 else 210 if i==7 else 240),interpolation=c.INTER_AREA))
c.imwrite('preview.png',np.hstack([c.copyMakeBorder(f,(300-len(f))//2,(300-len(f))//2,0,0,0) for f in a]))
