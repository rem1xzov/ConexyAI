from scan import *
import subprocess as sp,imageio_ffmpeg as ff
def audio(p):return sp.check_output([ff.get_ffmpeg_exe(),'-loglevel','error','-i',p,'-map','0:a','-c','copy','-f','adts','-'])
for i,n,frames in [(7,'Protest',[106,108,135,150,166,206,213,229,248,269,290,316,343,368,384,400,419,430]),(9,'Conexy',[0,40,75,88,89,110,138,169,188,213,241,250,265,285,303,324,341,365,385,407,422,441,467,487,501,519,540,580,585,586])]:
 v=c.VideoCapture(n+'-v2.mp4');a=[];j=0
 while True:
  ok,f=v.read()
  if not ok:break
  if j in frames:a.append(c.resize(f[350:1250] if i==7 else f,(161,161),interpolation=c.INTER_AREA))
  j+=1
 print(n,j,audio(path(i))==audio(n+'-v2.mp4'))
 c.imwrite(n+'-check.jpg',np.vstack([np.hstack(a[k:k+6]) for k in range(0,len(a),6)]))
