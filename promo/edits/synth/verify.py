import cv2 as c,numpy as np,subprocess as sp,imageio_ffmpeg as ff
v=c.VideoCapture('../Conexy-v3.mp4');a=[];j=0
while True:
 ok,f=v.read()
 if not ok:break
 if j in [76,113,145,179,192,218,237,251,276,296,308,330,350,375,392,412,429,450,470,484,501,525,552,580]:a.append(c.resize(f,(156,156),interpolation=c.INTER_AREA))
 j+=1
def audio(n):return sp.check_output([ff.get_ffmpeg_exe(),'-loglevel','error','-i','../Conexy-v%d.mp4'%n,'-map','0:a','-c','copy','-f','adts','-'])
print(j,audio(2)==audio(3));c.imwrite('qa.jpg',np.vstack([np.hstack(a[k:k+6]) for k in range(0,len(a),6)]))
