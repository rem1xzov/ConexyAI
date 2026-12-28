import cv2 as c,numpy as np,subprocess as sp,imageio_ffmpeg as ff,math,functools
from PIL import Image,ImageDraw,ImageFont
B=(6,6,14);W=(249,249,255);G=(149,149,164)
exec(open('../recut.py',encoding='utf-8-sig').read().split('def mat')[1].split('def tile')[0].join(['def mat','']))
C=(67,232,255);P=(173,121,255);B=(6,6,14)
src=open('site/index.html',encoding='utf8').read().splitlines()
def osc(j):
 f=bg(B);x=np.arange(900);v=(x-450)/450
 for k in range(24):
  y=450+np.sin(v*8+k*.088+j*.23)*np.exp(-v*v*4)*(170+40*np.sin(j*.33))+k*2
  c.polylines(f,[np.column_stack((x,y)).astype('int32')],False,(255,220-k*7,60+k*5),1,c.LINE_AA)
 return f
def overlay(f,s,y,size,col=W,font='arialbd'):
 im=Image.fromarray(f[:,:,::-1]);txt(im,450,y,s,size,col,font);return arr(im)
def lines(pos,j):
 im=mat(900,900,B);txt(im,50,62,'ConexyAI   /   index.html',32,C,'consolab','lm')
 for n in range(14):
  l=src[pos+n-1].strip()
  txt(im,48,141+n*52-j*2,str(pos+n),23,G,'consola','lm')
  txt(im,122,141+n*52-j*2,l[:44],29,C if 'Oscillator' in l or 'depth' in l else P if 'const' in l else W,'consolab','lm')
 return arr(im)
def zoom(f,x,y,w):
 w=min(w,900);return frame(f,max(w/2,min(900-w/2,x)),max(w/2,min(900-w/2,y)),w)
v=c.VideoCapture('../Conexy-v2.mp4')
p=sp.Popen([ff.get_ffmpeg_exe(),'-loglevel','error','-y','-f','rawvideo','-pix_fmt','bgr24','-s','900x900','-r','30','-i','-','-i','../Conexy-v2.mp4','-map','0:v','-map','1:a','-c:a','copy','-c:v','libx264','-preset','veryfast','-threads','6','-crf','15','-pix_fmt','yuv420p','-movflags','+faststart','../Conexy-v3.mp4'],stdin=sp.PIPE)
beats=[187,197,207,228,245,255,266,275,287,302,323,332,341,364,383,401,422,439,460,478,486,495,507,514,534,553]
for j in range(587):
 if j<89:f=v.read()[1]
 elif j<124:
  f=osc(j);f=overlay(f,'А ЕСЛИ',163,85);f=overlay(f,'НАПИСАТЬ ЗВУК?',746,76)
 elif j<166:
  f=osc(j);f=c.convertScaleAbs(f,alpha=.33);mark(f,450,277,int(42+122*ease((j-124)/12)),C);f=overlay(f,'ConexyAI',457,106);f=overlay(f,'«Создай синтезатор',633,60);f=overlay(f,'в одном HTML-файле»',710,60)
 elif j<187:f=lines(305,j-166)
 else:
  f=c.imread('frames/%s.jpg'%j)
  if j<207:f=zoom(f,230 if j<197 else 339,800,285+(j-187)*5)
  elif j<228:f=zoom(f,450,304,350+90*ease((j-207)/20))
  elif j<245:f=zoom(f,162,183,300+7*(j-228))
  elif j<266:f=zoom(f,450,450,900)
  elif j<287:f=zoom(f,330+(j-266)*10,670,405)
  elif j<302:f=lines(637,j-287)
  elif j<323:
   a=f[160:460];f=np.vstack([np.roll(a,40,axis=1),a,np.roll(a,-40,axis=1)])
  elif j<341:f=zoom(f,450,450,900)
  elif j<364:f=zoom(f,655,792,320+5*(j-341))
  elif j<383:f=zoom(f,650,565,357+4*(j-364))
  elif j<401:f=zoom(f,440,310,320+80*ease((j-383)/17))
  elif j<422:f=zoom(f,450,450,900)
  elif j<439:f=zoom(f,380,800,310+(j-422)*7)
  elif j<460:f=zoom(f,450,320,350+550*ease((j-439)/21))
  elif j<478:f=zoom(f,195,142,366)
  elif j<495:f=zoom(f,339 if j<486 else 449,765,450)
  elif j<534:f=zoom(f,450,450,900)
  else:
   f=zoom(f,450,308,350);f=c.convertScaleAbs(f,alpha=.38)
   mark(f,450,316,int(190+48*ease((j-534)/11)),W);f=overlay(f,'ConexyAI',535,115);f=overlay(f,'conexyai.ru',688,43,C,'consolab')
 if j in [89,124,187,245,302,341,401,495,534]:f=c.addWeighted(f,.76,np.full_like(f,255),.24,0)
 if j in beats:f[:,:,0]=np.roll(f[:,:,0],6,1)
 p.stdin.write(f.tobytes())
p.stdin.close();assert p.wait()==0


