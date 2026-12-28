from scan import *
from PIL import Image,ImageFont,ImageDraw
import subprocess as sp,imageio_ffmpeg as ff,functools,math
exec(open('recut.py',encoding='utf-8-sig').read().split("R='../realtake/'")[1].split('def tile')[0])
v=c.VideoCapture(path(9));frames=[]
while True:
 ok,f=v.read()
 if not ok:break
 frames.append(f)
def crop(f,x,y,w):
 return c.warpAffine(f,np.float32([[w/720,0,x-w/2],[0,w/720,y-w/2]]),(720,720),flags=c.INTER_LINEAR|c.WARP_INVERSE_MAP,borderMode=c.BORDER_REFLECT_101)
def tag(f,s,y,n=48):
 im=Image.fromarray(f[:,:,::-1])
 for k in range(1,5):txt(im,360,y+k,s,n,(20,20,20),'georgiab')
 txt(im,360,y,s,n,(255,255,255),'georgiab')
 return arr(im)
def edit(j):
 f=frames[j].copy()
 if j<108:return f
 if j<124:
  roi=f[309:406,296:424];m=c.dilate(np.uint8(roi[:,:,0]>123)*255,np.ones((7,7),np.uint8))
  roi[:]=c.inpaint(roi,m,4,c.INPAINT_TELEA);mark(f,360,360,98)
 elif j<182:
  r=int(np.interp(j,[124,145,146,165,166,181],[77,85,136,145,236,242]))
  m=np.zeros((720,720),np.uint8);q=round(.7*r)
  for a in [-1,1]:
   for b in [-1,1]:c.circle(m,(360+a*q,360+b*q),r-q,255,-1)
  c.rectangle(m,(360-r,360-q),(360+r,360+q),255,-1);c.rectangle(m,(360-q,360-r),(360+q,360+r),255,-1)
  f[m>0]=10;mark(f,360,360,int(r*1.52))
 elif j<204:
  t=(j-182)/22;f=crop(frames[204+int(t*18)],280,330,424+104*t);f=tag(c.convertScaleAbs(f,alpha=.64),'Conexy',360,73)
 elif j<243:pass
 elif j<263:f=crop(f,226,207,394)
 elif j<283:f=crop(f,181,345,333)
 elif j<299:f=crop(f,360,391,653)
 elif j<318:
  f=crop(frames[454+j-299],360,360,706-(j-299)*6);f=tag(c.convertScaleAbs(f,alpha=.62),'Efficiency.',360,55)
 elif j<337:
  f=crop(frames[283+int((j-318)*.81)],370,503,423);f=tag(c.convertScaleAbs(f,alpha=.66),'Code.',360,60)
 elif j<357:
  im=mat(720,720,(5,5,5));txt(im,360,360,'Hi, I’m Conexy.',59,W);txt(im,360,437,'What are we building today?',32,W,'arial')
  f=arr(im);mark(f,360,213,139);f=c.warpAffine(f,c.getRotationMatrix2D((360,360),12-(j-337)*.41,1+(j-337)*.01),(720,720),borderValue=(5,5,5))
 elif j<376:f=crop(f,360,390,650)
 elif j<394:pass
 elif j<414:f=crop(f,357,346,595)
 elif j<435:f=crop(f,355,223,352)
 elif j<454:f=crop(f,335,201,383)
 elif j<493:pass
 else:
  if j<511:f=crop(frames[376+j-493],360,360,640-12*(j-493))
  else:
   t=(j-511)/75
   k=round(9-9*math.cos(t*math.pi*3))
   f=crop(frames[204+k],275,340,525-105*t)
   f=c.convertScaleAbs(f,alpha=max(.03,1-t*1.12))
   if j>=521:
    a=ease((j-521)/13);mark(f,360,343,int(257*a),tuple([int(255*a)]*3))
   if j>=536:f=tag(f,'Conexy',522,63)
 return f
p=sp.Popen([ff.get_ffmpeg_exe(),'-loglevel','error','-y','-f','rawvideo','-pix_fmt','bgr24','-s','720x720','-r','30','-i','-','-i',path(9),'-map','0:v','-map','1:a','-c:a','copy','-c:v','libx264','-preset','veryfast','-threads','5','-crf','14','-pix_fmt','yuv420p','-movflags','+faststart','Conexy-v4.mp4'],stdin=sp.PIPE)
for j in range(len(frames)):p.stdin.write(edit(j).tobytes())
p.stdin.close();assert p.wait()==0
