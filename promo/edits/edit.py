from scan import *
from PIL import Image,ImageDraw,ImageFont
import subprocess as sp,imageio_ffmpeg as ff
def text(f,s,x,y,n,font='georgiab',color='white'):
 im=Image.fromarray(f[:,:,::-1]);d=ImageDraw.Draw(im);d.text((x,y),s,font=ImageFont.truetype('C:/Windows/Fonts/'+font+'.ttf',n),anchor='mm',fill=color);return np.asarray(im)[:,:,::-1].copy()
def mark(f,x,y,w,color=(255,255,255)):
 pts=np.array([[-256,-50],[0,-218],[256,-50],[216,11],[0,-131],[-216,11]])
 for dy in [0,170]:c.fillPoly(f,[np.int32((pts+[0,dy])*w/512+[x,y])],color,lineType=c.LINE_AA)
def badge(f,x,y,r):
 c.circle(f,(x,y),r,(12,12,12),-1,c.LINE_AA);mark(f,x,y,int(r*1.45))
def graph(f):
 f=c.resize(f,(1152,2048),interpolation=c.INTER_CUBIC)
 f[441:1748]=255
 raw=f.copy();v=c.VideoCapture(path(6));src=c.resize(v.read()[1],(1152,2048),interpolation=c.INTER_CUBIC)
 f=text(f,'WHO DEVS ACTUALLY WANT TO CODE WITH',576,487,38,'impact','black')
 for j in range(10):
  sy=round((288+j*52.5)*2);y=711+j*103
  f[y-44:y+54,141:249]=src[sy-43:sy+55,626:734]
  f[y-43:y+27,234:250]=255
 badge(f,195,565,45);f=text(f,'Conexy',195,634,34,'arialbd','black')
 for j in range(10):
  y=603+j*114;sy=round((288+j*52.5)*2)
  f[y-45:y+45,905:975]=src[sy-45:sy+45,1019:1089]
  c.arrowedLine(f,(893,y),(283,523+j*12),(143,66,8),3,c.LINE_AA,tipLength=11/np.hypot(610,y-523-j*12))
 return f
def erase(f,x,y,w,h):
 l=f[y:y+h,x-3:x].mean(1);r=f[y:y+h,x+w:x+w+3].mean(1);f[y:y+h,x:x+w]=np.linspace(l,r,w,axis=1)
def protest(f,j):
 if 110<=j<=140:
  x,y,r=(316,440,59) if j<128 else (324,439,133)
  x,y,r={137:(309,451,129),138:(282,473,118),139:(246,505,103),140:(199,546,82)}.get(j,(x,y,r))
  area=f[285:650,77:490];b,g,a=c.split(area);mask=np.uint8((a>162)&(g>65)&(c.subtract(a,g)>45)&(c.absdiff(g,b)<49))*255
  area[:]=c.inpaint(area,c.dilate(mask,np.ones((7,7),np.uint8)),4,c.INPAINT_TELEA)
  badge(f,x,y,r)
 if 142<=j<426:
  erase(f,11,694,64,61);badge(f,43,724,25)
 if 178<=j<208 or 242<=j<278:
  y=493 if j>=242 else 493-(j-192)*6 if j>=192 else 493
  roi=f[317:536,155:425];m=c.dilate(np.uint8(roi.min(2)>137)*255,np.ones((9,9),np.uint8));yy,xx=np.where(m)
  if len(yy):y=317+int(np.median(yy))
  if j>=242:erase(f,164,463,248,37);y=479
  else:roi[:]=c.inpaint(roi,m,5,c.INPAINT_TELEA)
  if 178<=j<191 or 242<=j<258:f=text(f,'Conexy AI',288,y,38,'georgia')
  else:
   mark(f,203,y,41);f=text(f,'Conexy',318,y-2,44)
 return f
def deep(f,j):
 if 124<=j<=181:
  r=int(np.interp(j,[124,145,146,165,166,181],[76,85,136,145,236,242]))
  m=np.zeros((720,720),np.uint8);c.rectangle(m,(360-r+int(.29*r),360-r),(360+r-int(.29*r),360+r),255,-1);c.rectangle(m,(360-r,360-r+int(.29*r)),(360+r,360+r-int(.29*r)),255,-1)
  for a in [-1,1]:
   for b in [-1,1]:c.circle(m,(360+a*int(.71*r),360+b*int(.71*r)),int(.29*r)+1,255,-1)
  f[m>0]=12;mark(f,360,360,int(r*1.48))
 if 263<=j<282 or 318<=j<337 or 435<=j<454 or 493<=j<511:
  start=max(k for k in [263,318,435,493] if k<=j)
  im=c.imread('../realtake/spin/%d.jpg'%((j-start)*3)) if start in (263,435) else c.imread('../realtake/'+('list' if start==318 else 'total')+'.jpg')
  y=int((410 if start==263 else 420 if start==318 else 387 if start==435 else 494)*2.8)
  a=int(536-(j-start)*3);f=c.resize(im[y-a:y+a,546-a:546+a],(720,720))
 if 337<=j<357:
  f[:]=5;mark(f,360,215,146);f=text(f,'Hi, I’m Conexy.',360,365,61,'arialbd');f=text(f,'What are we building today?',360,448,33,'arial')
  f=c.warpAffine(f,c.getRotationMatrix2D((360,360),11-(j-337)*.38,1+(j-337)*.009),(720,720))
 if j==519:deep.end=f.copy()
 if j>519:
  f=c.convertScaleAbs(deep.end,alpha=max(.04,1-(j-519)/59));a=min(1,(j-519)/13);mark(f,360,340,int(260*a),tuple([int(255*a)]*3))
  if j>535:f=text(f,'Conexy',360,518,65)
 return f
def render(i):
 v=c.VideoCapture(path(i));name={6:'Hypergamy',7:'Protest',9:'Conexy'}[i];w,h={6:(1152,2048),7:(576,1024),9:(720,720)}[i]
 p=sp.Popen([ff.get_ffmpeg_exe(),'-loglevel','error','-y','-f','rawvideo','-pix_fmt','bgr24','-s',f'{w}x{h}','-r','30','-i','-','-i',path(i),'-map','0:v','-map','1:a','-c:a','copy','-c:v','libx264','-threads','4','-preset','veryfast','-crf','15','-pix_fmt','yuv420p','-movflags','+faststart',name+'.mp4'],stdin=sp.PIPE)
 for j in range(int(v.get(7))):
  if i!=6 or j==0:f=v.read()[1]
  if i==6 and j==0:f=graph(f);c.imwrite('graph.png',f)
  if i==7:f=protest(f,j)
  if i==9:f=deep(f,j)
  p.stdin.write(f.tobytes())
 p.stdin.close();assert p.wait()==0
if __name__=='__main__':
 import sys
 for i in sys.argv[1:]:render(int(i))

