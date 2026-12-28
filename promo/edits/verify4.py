from scan import *
import subprocess as sp,imageio_ffmpeg as ff
v=c.VideoCapture('Conexy-v4.mp4');a=[];j=0;z=[]
while True:
 ok,f=v.read()
 if not ok:break
 if j in [0,19,78,107,108,122,124,145,146,165,166,181,187,209,230,243,260,271,282,296,305,324,345,359,380,396,419,440,465,486,500,518,532,549,573,586]:a.append(c.resize(f,(159,159),interpolation=c.INTER_AREA))
 if j in [111,123,136,180,214,278,345,463,557]:z.append(c.resize(f,(200,200),interpolation=c.INTER_AREA))
 j+=1
def audio(n):return sp.check_output([ff.get_ffmpeg_exe(),'-loglevel','error','-i',n,'-map','0:a','-c','copy','-f','adts','-'])
print(j,audio(path(9))==audio('Conexy-v4.mp4'))
c.imwrite('qa4.jpg',np.vstack([np.hstack(a[k:k+6]) for k in range(0,len(a),6)]))
c.imwrite('preview4.jpg',np.hstack(z[3:]))
