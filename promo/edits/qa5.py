from new import *
import subprocess as sp,imageio_ffmpeg as ff
def sound(p):return sp.check_output([ff.get_ffmpeg_exe(),'-loglevel','error','-i',p,'-map','0:a','-c','copy','-f','adts','-'])
for i,n,seq in [(768,'Lineup',[8,40,90,132,170,235]),(769,'Spin',[5,40,110,211,403,557]),(772,'Gravity',[5,202,662,995,1444,1599])]:
 v=c.VideoCapture(n+'.mp4');print(n,v.get(7),sound(path(i))==sound(n+'.mp4'));a=[]
 for j in seq:
  v.set(1,j);f=v.read()[1]
  if i==769:f=f[360:900]
  a.append(c.resize(f,(270,202),interpolation=c.INTER_AREA))
 c.imwrite(n+'-preview.jpg',np.vstack([np.hstack(a[:3]),np.hstack(a[3:])]))
