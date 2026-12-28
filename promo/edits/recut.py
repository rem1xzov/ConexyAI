from scan import *
from PIL import Image,ImageFont,ImageDraw
import imageio_ffmpeg as ff,subprocess as sp,math,re,functools,json
R='../realtake/'
B=(13,13,14);W=(248,245,237);A=(255,99,29);G=(142,151,154)
def mat(w,h,b=B):return Image.new('RGB',(w,h),b)
@functools.cache
def font(n,f):return ImageFont.truetype('C:/Windows/Fonts/'+f+'.ttf',n)
def txt(im,x,y,s,n,col=W,f='arialbd',anchor='mm'):
 ImageDraw.Draw(im).text((x,y),s,font=font(n,f),fill=col,anchor=anchor)
def arr(im):return c.cvtColor(np.asarray(im),c.COLOR_RGB2BGR)
def mark(f,x,y,w,col=W):
 for k in (0,170):
  pts=np.array([[-256,-50],[0,-218],[256,-50],[216,11],[0,-131],[-216,11]])+[0,k]
  c.fillPoly(f,[np.int32(pts*w/512+[x,y])],col[::-1],lineType=c.LINE_AA)
def bg(col=B):return np.full((900,900,3),col[::-1],np.uint8)
def ease(t):return 1-(1-min(1,max(0,t)))**4
def frame(a,x,y,w,h=900):
 z=w/900
 return c.warpAffine(a,np.float32([[z,0,x-w/2],[0,z,y-z*h/2]]),(900,h),flags=c.INTER_LINEAR|c.WARP_INVERSE_MAP,borderMode=c.BORDER_REPLICATE)
def tile(t,col=A):
 f=bg(); w=120+245*ease(t*2.7)
 for l in range(13,0,-1):
  u=(l/13+t*.8)%1;mark(f,450,450,w+1580*u,tuple(int(b*(1-u)*.28) for b in col))
 mark(f,450,450,w,W);return f
def title(s,n,sub='',col=W,base=B):
 im=mat(900,900,base);txt(im,450,445,s,n,col,'impact')
 if sub:txt(im,450,603,sub,38,A,'consolab')
 return arr(im)
def brand(t):
 im=mat(900,900);txt(im,450,537,'Conexy',143,W,'georgiab');txt(im,450,708,'conexyai.ru',44,A,'consolab')
 f=arr(im);mark(f,450,291,190+95*ease(t*3));return frame(f,450,450,930-55*ease(t))
src=open(R+'fix/index.html',encoding='utf8').read().splitlines()
def sheet():
 im=mat(1700,len(src)*44+150)
 for j,line in enumerate(src):
  y=55+j*44;txt(im,89,y,str(j+1),26,(98,100,103),'consola','rm');x=131
  for s in re.split(r'(\b(?:function|return|var|if|else|new|for|true|false|document)\b|"[^"]*"|#[0-9a-fA-F]{3,6}\b)',line):
   color=A if s in 'function return var if else new for true false document'.split() else (159,222,193) if s.startswith(('"','#')) else W
   txt(im,x,y,s,34,color,'consola','lm');x+=font(34,'consola').getlength(s)
 return arr(im)
code=sheet()
def loc(s):return next(i for i,l in enumerate(src) if s in l)
def snippet(s,t,span,w=1020):
 i=loc(s);f=frame(code,w/2,55+44*(i+5+span*t),w)
 f[:95]=B[::-1];f[93:95]=A[::-1]
 c.putText(f,'ConexyAI   /   index.html',(46,62),c.FONT_HERSHEY_DUPLEX,1.08,W[::-1],2,c.LINE_AA);return f
log=[json.loads(l) for l in open(R+'run.log',encoding='utf8')]
events=[(t,json.loads(s)) for t,k,s in log[3:7]]
def terminal(t):
 im=mat(900,900);txt(im,65,112,'ConexyAI   /   CLI',46,A,'consolab','lm')
 for j,s in enumerate(['Сделай с нуля мобильный сайт','винилового магазина ИГЛА.']):
  txt(im,65,246+j*62,s[:max(0,int(t*158)-j*29)],44,W,'arialbd','lm')
 for k,(time,e) in enumerate(events):
  if t<.34+k*.106:continue
  s=e['name'] if e['stage']=='started' else e['detail']
  txt(im,65,464+75*k,f'{time/1000:06.3f}',32,G,'consola','lm');txt(im,215,464+75*k,s,35,A if k==3 else W,'consolab','lm')
 return arr(im)
def site(name):return c.imread(R+name+'.jpg')
screens={n:site(n) for n in ('main','list','selected','second','total')}
def disc(j,w):return frame(site('spin/'+str(j%72)),546,1165,w)
def page(n,y,w=1092):return frame(screens[n],546,y*2.8,w)
def vinyl(t,j):
 if t<.25:return page('main',200+170*ease(t*4))
 if t<.65:return disc(j,1080-180*(t-.25))
 return page('main',416+161*ease((t-.65)/.35))
def cut(t,j):
 f=page('list' if t<.35 else 'selected',390+12*t)
 if .25<t<.52:c.circle(f,(800,461),int(18+200*(t-.25)),A[::-1],5,c.LINE_AA)
 return f
def checkout(t):return page('total',450+60*ease(t*2),1090-55*ease(t))
def rgbflash(f,j):
 if j==0:return c.addWeighted(f,.65,np.full_like(f,255),.35,0)
 if j<4:f[:,:,2]=np.roll(f[:,:,2],(4-j)*4,1)
 return f
v=c.VideoCapture('../Conexy-1.mp4');mobile=[]
for i in range(60):
 f=v.read()[1];mobile.append(f[244:1100,126:954].copy())
v.release()
def make(i):
 h=1600 if i==7 else 900;name='Protest-v2' if i==7 else 'Conexy-v2';v=c.VideoCapture(path(i));N=int(v.get(7));stop=108 if i==7 else 89
 clips=[]
 for j in range(stop):clips.append(v.read()[1])
 v.release()
 p=sp.Popen([ff.get_ffmpeg_exe(),'-loglevel','error','-y','-f','rawvideo','-pix_fmt','bgr24','-s',f'900x{h}','-r','30','-i','-','-i',path(i),'-map','0:v','-map','1:a','-c:a','copy','-c:v','libx264','-preset','veryfast','-threads','5','-crf','15','-pix_fmt','yuv420p','-movflags','+faststart',name+'.mp4'],stdin=sp.PIPE)
 cuts=[108,127,142,159,178,208,224,242,258,278,306,327,353,377,396,410,435] if i==7 else [89,104,123,146,166,182,204,223,243,263,282,299,318,337,357,376,394,414,435,454,475,493,511,534,587]
 for j in range(N):
  if j<stop:
   if i==7:f=c.resize(clips[j][262:762],(900,782))
   else:f=c.resize(clips[j if j>=17 else 17],(900,900))
  else:
   k=next(n for n,a in enumerate(cuts) if j<cuts[n+1]);a=cuts[k];d=j-a;t=d/(cuts[k+1]-a)
   if i==7:
    if a==108:f=frame(title('AI IS BAD.',185),450,450,965-100*ease(t))
    elif a==127:f=title('BAD?',260,'',B,A)
    elif a==142:f=tile(t)
    elif a==159:f=frame(title('CONEXY',192),450,450,1200-310*ease(t))
    elif a==178:f=terminal(t)
    elif a==208:f=snippet('<body',t,22)
    elif a==224:f=snippet('function addToCart',t,3,1110)
    elif a==242:f=page('main',195+221*ease(t))
    elif a==258:f=disc(j,1120-420*ease(t))
    elif a==278:f=disc(j,750+350*ease(t))
    elif a==306:f=cut(t,j)
    elif a==327:f=page('second',532+28*ease(t))
    elif a==353:f=checkout(t)
    elif a==377:f=disc(j,1050-730*ease(t))
    elif a==396:f=tile(t)
    else:f=brand((j-410)/24)
   else:
    if a==89:f=title('NEXT.',230,'',B,W)
    elif a in (104,123,146):
     f=bg(W if a==104 else B);mark(f,450,450,int({104:154,123:305,146:510}[a]+35*t),B if a==104 else W)
    elif a==166:f=tile(t)
    elif a==182:f=frame(title('CONEXY',195),450,450,1030-145*ease(t))
    elif a==204:f=frame(mobile[int(22+28*t)],414,414,820-25*t)
    elif a==223:f=terminal(t)
    elif a in (243,263,282,299):f=snippet({243:'<!DOCTYPE',263:'@keyframes',282:'function selectAlbum',299:'function addToCart'}[a],t,10 if a!=299 else 2,1120)
    elif a==318:f=page('main',180+80*t)
    elif a==337:f=disc(j,1630-620*ease(t))
    elif a==357:f=disc(j,1030-450*ease(t))
    elif a==376:f=page('main',560+45*ease(t))
    elif a==394:f=cut(t,j)
    elif a==414:f=page('second',525+52*t)
    elif a==435:f=snippet('function renderCart',t,14)
    elif a==454:f=checkout(t)
    elif a==475:f=page('total',515,996-125*t)
    elif a==493:f=disc(j,1060-850*ease(t))
    elif a==511:f=tile(t)
    else:f=brand(t)
   if a in [108,142,208,242,327,396,104,166,204,243,318,357,435,511]:f=rgbflash(f,d)
  if i==7:
   canvas=np.zeros((1600,900,3),np.uint8);y=(1600-len(f))//2;canvas[y:y+len(f)]=f;f=canvas
  p.stdin.write(f.tobytes())
 p.stdin.close();assert p.wait()==0
for i in [7,9]:make(i)

