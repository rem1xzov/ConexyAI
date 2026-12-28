from new import *
import subprocess as sp,imageio_ffmpeg as ff,sys
def output(i,name,w,h,fps):
 return sp.Popen([ff.get_ffmpeg_exe(),'-loglevel','error','-y','-f','rawvideo','-pix_fmt','bgr24','-s',f'{w}x{h}','-r',str(fps),'-i','-','-i',path(i),'-map','0:v','-map','1:a','-c:a','copy','-c:v','libx264','-threads','6','-preset','veryfast','-crf','15','-pix_fmt','yuv420p','-movflags','+faststart',name+'.mp4'],stdin=sp.PIPE)
def polys(x,y,w):
 return [(np.array([[-256,-50],[0,-218],[256,-50],[216,11],[0,-131],[-216,11]])+[0,k])*w/512+[x,y] for k in (0,170)]
def spin(j):
 a=j*2*np.pi/166.2;im=np.zeros((600,600,3),np.uint8)
 for q in polys(0,0,254):
  for z in np.linspace(-12,12,30)*np.sign(np.cos(a)):
   x=q[:,0]*np.cos(a)+z*np.sin(a);depth=-q[:,0]*np.sin(a)+z*np.cos(a)
   r=np.column_stack([x,q[:,1]+depth*.14])*(860/(860-depth[:,None]))
   col=(30,36,206) if abs(z)<11.95 else (245,247,255)
   c.fillPoly(im,[np.int32(300+r*2)],col,lineType=16)
 im=c.resize(im,(300,300),interpolation=c.INTER_AREA)
 glow=c.GaussianBlur(im[:,:,2],(0,0),9);im[:,:,2]=c.add(im[:,:,2],glow//2)
 return im
if __name__=='__main__':
 for i,name in [(768,'Lineup'),(769,'Spin')]:
  v=c.VideoCapture(path(i));p=output(i,name,int(v.get(3)),int(v.get(4)),int(v.get(5)))
  y,x=np.mgrid[-200:200,-300:300];alpha=np.uint8(np.clip((np.hypot(np.maximum(abs(x)-125,0),y)-111)/68,0,1)*255)
  for j in range(int(v.get(7))):
   f=v.read()[1]
   if i==768:
    if 160<=j<=191 or 232<=j<=240 or j in (252,264,276,288,300,312):
     f[201:375,297:471]=np.median(f[190:200,300:465],axis=(0,1))
     c.fillPoly(f,[np.int32(q) for q in polys(384,288,138)],(27,24,24),lineType=16)
   else:
    roi=f[436:836,60:660];roi[:]=c.multiply(roi,c.merge([alpha]*3),scale=1/255)
    f[486:786,210:510]=c.add(f[486:786,210:510],spin(j))
   p.stdin.write(f.tobytes())
  p.stdin.close();assert p.wait()==0
